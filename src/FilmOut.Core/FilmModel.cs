using System.Globalization;
using System.Text;

namespace FilmOut.Core;

/// <summary>One chart patch as measured from a scan.</summary>
public sealed record PatchMeasurement(
    int Frame,
    int Patch,
    string Kind,
    double[] Display,
    double Seconds,
    double[] Scan,
    double[] Spread,
    string Source);

/// <summary>
/// A model of the whole chain from display code values to scanned code values:
///
///   display code d ─► light L = d^gamma + glow
///                  ─► layer exposure E = M · L          (M: which primaries expose which layer)
///                  ─► x = log10 E + p · log10(t / tref) (p: reciprocity, per layer)
///                  ─► layer density D = curve(x)         (one monotone characteristic curve per layer)
///                  ─► scan density D' = A · D            (A: dye impurities and scanner crosstalk)
///                  ─► scan code = encode(10^-D')         (the scan file's encoding)
///
/// Every step is invertible, so the model can be run backwards to find the display values that
/// produce a wanted scan. Parameters are fitted to chart measurements by <see cref="FilmModelFitter"/>.
/// </summary>
public sealed class FilmModel
{
    public int Version { get; set; } = 1;
    public double DisplayGamma { get; set; } = 2.2;
    public double ReferenceSeconds { get; set; } = 1;
    public SourceEncoding ScanEncoding { get; set; } = SourceEncoding.Srgb;
    /// <summary>Display black level plus flare, relative to white.</summary>
    public double Glow { get; set; } = 0.001;
    /// <summary>Off-diagonal terms of M, in the order 01, 02, 10, 12, 20, 21.</summary>
    public double[] ExposureCrosstalk { get; set; } = new double[6];
    /// <summary>Schwarzschild exponents per layer (1 = reciprocity holds).</summary>
    public double[] Reciprocity { get; set; } = [1, 1, 1];
    /// <summary>Off-diagonal terms of A, in the order 01, 02, 10, 12, 20, 21.</summary>
    public double[] DyeCrosstalk { get; set; } = new double[6];
    /// <summary>log10 exposure of the first curve knot.</summary>
    public double CurveStart { get; set; }
    public double CurveStep { get; set; } = 0.25;
    /// <summary>Density at each knot, per layer (red, green, blue). Monotone.</summary>
    public double[][] Curves { get; set; } = [[0, 1], [0, 1], [0, 1]];

    private Evaluator? _evaluator;

    /// <summary>Call after changing any parameter.</summary>
    public void Invalidate() => _evaluator = null;

    internal Evaluator Eval => _evaluator ??= new Evaluator(this);

    public void Forward(ReadOnlySpan<double> display, double seconds, Span<double> scan) => Eval.Forward(display, seconds, scan);

    /// <summary>Display code values (at the reference time) that best produce the given scan code values.</summary>
    public (double[] Display, double ErrorSquared) Inverse(ReadOnlySpan<double> scan, IReadOnlyList<(double[] Display, double[] Predicted)>? starts = null)
    {
        var e = Eval;
        var y = scan.ToArray();
        var (d1, e1) = e.Solve(y, e.ParametricInverse(y));
        if (starts is null || starts.Count == 0 || e1 < 1e-10) return (d1, e1);

        int best = 0;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < starts.Count; i++)
        {
            var p = starts[i].Predicted;
            double dist = (p[0] - y[0]) * (p[0] - y[0]) + (p[1] - y[1]) * (p[1] - y[1]) + (p[2] - y[2]) * (p[2] - y[2]);
            if (dist < bestDistance) { bestDistance = dist; best = i; }
        }
        var (d2, e2) = e.Solve(y, (double[])starts[best].Display.Clone());
        return e2 < e1 ? (d2, e2) : (d1, e1);
    }

    /// <summary>
    /// Bakes the inverse into a 3D LUT: target scan code values (red fastest) to display code values.
    /// Returns the LUT and the fraction of targets the stock can't reach at the reference time.
    /// </summary>
    public (float[] Lut, double UnreachableFraction) BuildInverseLut(int size, IReadOnlyList<double[]> startDisplays,
        IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var e = Eval;
        var starts = startDisplays.Select(d =>
        {
            var p = new double[3];
            e.Forward(d, ReferenceSeconds, p);
            return ((double[])d.Clone(), p);
        }).ToList();

        var lut = new float[size * size * size * 3];
        int unreachable = 0, done = 0;
        Parallel.For(0, size, new ParallelOptions { CancellationToken = cancel }, b =>
        {
            Span<double> y = stackalloc double[3];
            int localUnreachable = 0;
            for (int g = 0; g < size; g++)
            {
                for (int r = 0; r < size; r++)
                {
                    y[0] = r / (size - 1.0);
                    y[1] = g / (size - 1.0);
                    y[2] = b / (size - 1.0);
                    var (d, err) = Inverse(y, starts);
                    int i = ((b * size + g) * size + r) * 3;
                    lut[i] = (float)d[0];
                    lut[i + 1] = (float)d[1];
                    lut[i + 2] = (float)d[2];
                    if (err > 0.02 * 0.02) localUnreachable++;
                }
            }
            Interlocked.Add(ref unreachable, localUnreachable);
            progress?.Report(Interlocked.Increment(ref done) / (double)size);
        });
        return (lut, unreachable / (double)(size * size * size));
    }

    internal sealed class Evaluator
    {
        private readonly double _gamma, _ref, _glow, _start, _step;
        private readonly SourceEncoding _encoding;
        private readonly double[] _m, _mInv, _a, _aInv, _p;
        private readonly double[][] _v, _t;

        public Evaluator(FilmModel model)
        {
            _gamma = model.DisplayGamma;
            _ref = model.ReferenceSeconds;
            _glow = model.Glow;
            _encoding = model.ScanEncoding;
            _start = model.CurveStart;
            _step = model.CurveStep;
            _m = Matrix(model.ExposureCrosstalk);
            _a = Matrix(model.DyeCrosstalk);
            _mInv = Invert(_m);
            _aInv = Invert(_a);
            _p = model.Reciprocity;
            _v = model.Curves;
            _t = _v.Select(Tangents).ToArray();
        }

        private double[] Tangents(double[] v)
        {
            int n = v.Length;
            var m = new double[n];
            if (n < 2) return m;
            var dl = new double[n - 1];
            for (int k = 0; k < n - 1; k++) dl[k] = (v[k + 1] - v[k]) / _step;
            m[0] = dl[0];
            m[n - 1] = dl[n - 2];
            for (int k = 1; k < n - 1; k++)
                m[k] = dl[k - 1] * dl[k] <= 0 ? 0 : 2 / (1 / dl[k - 1] + 1 / dl[k]);
            return m;
        }

        public double Curve(int c, double x)
        {
            var v = _v[c];
            int n = v.Length;
            double t = (x - _start) / _step;
            if (t <= 0) return v[0];
            if (t >= n - 1) return v[n - 1];
            int k = Math.Min((int)t, n - 2);
            double s = t - k, s2 = s * s, s3 = s2 * s;
            var m = _t[c];
            return (2 * s3 - 3 * s2 + 1) * v[k] + (s3 - 2 * s2 + s) * _step * m[k]
                 + (-2 * s3 + 3 * s2) * v[k + 1] + (s3 - s2) * _step * m[k + 1];
        }

        public double CurveInverse(int c, double density)
        {
            var v = _v[c];
            double lo = _start, hi = _start + _step * (v.Length - 1);
            bool increasing = v[^1] >= v[0];
            for (int i = 0; i < 50; i++)
            {
                double mid = (lo + hi) / 2;
                bool below = Curve(c, mid) < density;
                if (below == increasing) lo = mid; else hi = mid;
            }
            return (lo + hi) / 2;
        }

        public void Forward(ReadOnlySpan<double> d, double seconds, Span<double> scan)
        {
            double l0 = Math.Pow(Math.Clamp(d[0], 0, 1), _gamma) + _glow;
            double l1 = Math.Pow(Math.Clamp(d[1], 0, 1), _gamma) + _glow;
            double l2 = Math.Pow(Math.Clamp(d[2], 0, 1), _gamma) + _glow;
            double logT = Math.Log10(Math.Max(seconds, 1e-6) / _ref);
            Span<double> dl = stackalloc double[3];
            for (int i = 0; i < 3; i++)
            {
                double e = _m[i * 3] * l0 + _m[i * 3 + 1] * l1 + _m[i * 3 + 2] * l2;
                dl[i] = Curve(i, Math.Log10(Math.Max(e, 1e-9)) + _p[i] * logT);
            }
            for (int c = 0; c < 3; c++)
            {
                double density = _a[c * 3] * dl[0] + _a[c * 3 + 1] * dl[1] + _a[c * 3 + 2] * dl[2];
                scan[c] = ColorMath.Encode(Math.Min(Math.Pow(10, -density), 1), _encoding);
            }
        }

        public double[] ParametricInverse(ReadOnlySpan<double> scan)
        {
            Span<double> dp = stackalloc double[3];
            for (int c = 0; c < 3; c++) dp[c] = -Math.Log10(Math.Max(ColorMath.Decode(scan[c], _encoding), 1e-4));
            Span<double> e = stackalloc double[3];
            for (int i = 0; i < 3; i++)
            {
                double layer = _aInv[i * 3] * dp[0] + _aInv[i * 3 + 1] * dp[1] + _aInv[i * 3 + 2] * dp[2];
                e[i] = Math.Pow(10, CurveInverse(i, layer));
            }
            var d = new double[3];
            for (int j = 0; j < 3; j++)
            {
                double l = _mInv[j * 3] * e[0] + _mInv[j * 3 + 1] * e[1] + _mInv[j * 3 + 2] * e[2] - _glow;
                d[j] = Math.Pow(Math.Clamp(l, 0, 1), 1 / _gamma);
            }
            return d;
        }

        /// <summary>Damped Gauss–Newton in display space, with backtracking and clamping to 0–1.</summary>
        public (double[] Display, double ErrorSquared) Solve(double[] y, double[] d)
        {
            Span<double> f = stackalloc double[3], fn = stackalloc double[3], probe = stackalloc double[3];
            Span<double> dd = stackalloc double[3], dn = stackalloc double[3];
            Span<double> j = stackalloc double[9];
            Span<double> a = stackalloc double[9];
            Span<double> g = stackalloc double[3];
            for (int i = 0; i < 3; i++) d[i] = Math.Clamp(d[i], 0, 1);
            Forward(d, _ref, f);
            double err = Sq(f, y), lambda = 1e-3;

            for (int iteration = 0; iteration < 25 && err > 1e-12; iteration++)
            {
                for (int col = 0; col < 3; col++)
                {
                    d.CopyTo(dd);
                    double h = d[col] > 0.5 ? -1e-4 : 1e-4;
                    dd[col] += h;
                    Forward(dd, _ref, probe);
                    for (int row = 0; row < 3; row++) j[row * 3 + col] = (probe[row] - f[row]) / h;
                }

                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 3; c++)
                        a[r * 3 + c] = j[r] * j[c] + j[3 + r] * j[3 + c] + j[6 + r] * j[6 + c];
                    g[r] = j[r] * (y[0] - f[0]) + j[3 + r] * (y[1] - f[1]) + j[6 + r] * (y[2] - f[2]);
                }
                double damping = lambda * ((a[0] + a[4] + a[8]) / 3 + 1e-9);
                a[0] += damping; a[4] += damping; a[8] += damping;
                if (!Solve3(a, g, out double s0, out double s1, out double s2)) break;

                dn[0] = Math.Clamp(d[0] + s0, 0, 1);
                dn[1] = Math.Clamp(d[1] + s1, 0, 1);
                dn[2] = Math.Clamp(d[2] + s2, 0, 1);
                Forward(dn, _ref, fn);
                double en = Sq(fn, y);
                if (en < err)
                {
                    dn.CopyTo(d);
                    fn.CopyTo(f);
                    err = en;
                    lambda = Math.Max(lambda * 0.3, 1e-9);
                }
                else
                {
                    lambda *= 10;
                    if (lambda > 1e8) break;
                }
            }
            return (d, err);
        }

        private static double Sq(ReadOnlySpan<double> a, double[] b) =>
            (a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2]);

        private static bool Solve3(ReadOnlySpan<double> a, ReadOnlySpan<double> b, out double x0, out double x1, out double x2)
        {
            double det = a[0] * (a[4] * a[8] - a[5] * a[7]) - a[1] * (a[3] * a[8] - a[5] * a[6]) + a[2] * (a[3] * a[7] - a[4] * a[6]);
            x0 = x1 = x2 = 0;
            if (Math.Abs(det) < 1e-300) return false;
            x0 = (b[0] * (a[4] * a[8] - a[5] * a[7]) - a[1] * (b[1] * a[8] - a[5] * b[2]) + a[2] * (b[1] * a[7] - a[4] * b[2])) / det;
            x1 = (a[0] * (b[1] * a[8] - a[5] * b[2]) - b[0] * (a[3] * a[8] - a[5] * a[6]) + a[2] * (a[3] * b[2] - b[1] * a[6])) / det;
            x2 = (a[0] * (a[4] * b[2] - b[1] * a[7]) - a[1] * (a[3] * b[2] - b[1] * a[6]) + b[0] * (a[3] * a[7] - a[4] * a[6])) / det;
            return true;
        }

        internal static double[] Matrix(double[] offDiagonal) =>
        [
            1, offDiagonal[0], offDiagonal[1],
            offDiagonal[2], 1, offDiagonal[3],
            offDiagonal[4], offDiagonal[5], 1,
        ];

        private static double[] Invert(double[] m)
        {
            double det = m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
            if (Math.Abs(det) < 1e-12) det = 1e-12;
            return
            [
                (m[4] * m[8] - m[5] * m[7]) / det, (m[2] * m[7] - m[1] * m[8]) / det, (m[1] * m[5] - m[2] * m[4]) / det,
                (m[5] * m[6] - m[3] * m[8]) / det, (m[0] * m[8] - m[2] * m[6]) / det, (m[2] * m[3] - m[0] * m[5]) / det,
                (m[3] * m[7] - m[4] * m[6]) / det, (m[1] * m[6] - m[0] * m[7]) / det, (m[0] * m[4] - m[1] * m[3]) / det,
            ];
        }
    }
}

public sealed record FitOptions(
    double DisplayGamma,
    double ReferenceSeconds,
    SourceEncoding ScanEncoding,
    int Knots = 12,
    double Smoothing = 0.3,
    double NoiseCode = 0.004,
    int LutSize = 33);

public sealed record FitReport(
    DateTime Fitted,
    int Patches,
    int Outliers,
    int Iterations,
    double RmsCode,
    double MeanDeltaE,
    double P95DeltaE,
    double MaxDeltaE,
    Dictionary<string, double> MeanDeltaEByKind,
    double UnreachableFraction,
    string Summary);

public sealed record FitResult(FilmModel Model, FitReport Report, float[] Lut, int LutSize);

/// <summary>Fits <see cref="FilmModel"/> to chart measurements with Levenberg–Marquardt.</summary>
public static class FilmModelFitter
{
    private const int Header = 16; // M (6), log glow (1), reciprocity (3), A (6)

    public static FitResult Fit(IReadOnlyList<PatchMeasurement> measurements, FitOptions o,
        IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var data = measurements.Where(m => m.Kind != "unused").ToList();
        int neutralCount = data.Count(IsNeutralAtReference(o));
        if (data.Count < 60 || neutralCount < 8)
            throw new InvalidOperationException(
                $"Fitting needs at least 60 measured patches including the neutral wedge at the reference time; there are {data.Count} patches and {neutralCount} neutral ones. Read the scans of all the main charts first.");

        int k = Math.Clamp(o.Knots, 6, 32);
        var problem = new Problem(data, o, k);
        bool fitReciprocity = data.Select(m => Math.Round(m.Seconds, 6)).Distinct().Count() >= 2;

        progress?.Report("Fitting the film model…");
        var p = problem.InitialParameters();
        var free = Enumerable.Range(0, p.Length).Select(i => fitReciprocity || i < 7 || i > 9).ToArray();
        int iterations = LevenbergMarquardt(problem, p, free, 300, progress, cancel);

        // Drop patches that disagree badly with everything else (dust, scratches, misreads) and refit.
        var model = problem.ToModel(p);
        var errors = data.Select(m => PatchError(model, m)).ToArray();
        double median = errors.Order().ElementAt(errors.Length / 2);
        var keep = data.Where((m, i) => errors[i] <= Math.Max(6 * median, 0.02)).ToList();
        int outliers = data.Count - keep.Count;
        if (outliers > 0)
        {
            progress?.Report($"Refitting without {outliers} outlying patch(es)…");
            problem = new Problem(keep, o, k, problem.KnotStart, problem.KnotStep, problem.Sign);
            iterations += LevenbergMarquardt(problem, p, free, 200, progress, cancel);
            model = problem.ToModel(p);
        }

        progress?.Report("Building the conversion LUT…");
        var startDisplays = keep.Where(m => Math.Abs(m.Seconds - o.ReferenceSeconds) < 1e-6 * o.ReferenceSeconds)
            .Select(m => m.Display).ToList();
        var lutProgress = new Progress<double>(f => progress?.Report($"Building the conversion LUT… {f:P0}"));
        var (lut, unreachable) = model.BuildInverseLut(o.LutSize, startDisplays, lutProgress, cancel);

        var report = BuildReport(model, keep, outliers, iterations, unreachable, o);
        return new FitResult(model, report, lut, o.LutSize);
    }

    private static Func<PatchMeasurement, bool> IsNeutralAtReference(FitOptions o) => m =>
        Math.Abs(m.Display[0] - m.Display[1]) < 1e-6 && Math.Abs(m.Display[1] - m.Display[2]) < 1e-6
        && Math.Abs(m.Seconds - o.ReferenceSeconds) < 1e-6 * o.ReferenceSeconds;

    private static double PatchError(FilmModel model, PatchMeasurement m)
    {
        Span<double> f = stackalloc double[3];
        model.Forward(m.Display, m.Seconds, f);
        return Math.Sqrt(((f[0] - m.Scan[0]) * (f[0] - m.Scan[0]) + (f[1] - m.Scan[1]) * (f[1] - m.Scan[1]) + (f[2] - m.Scan[2]) * (f[2] - m.Scan[2])) / 3);
    }

    private static FitReport BuildReport(FilmModel model, List<PatchMeasurement> data, int outliers, int iterations, double unreachable, FitOptions o)
    {
        var deltaE = new double[data.Count];
        double sumSq = 0;
        Span<double> f = stackalloc double[3];
        for (int i = 0; i < data.Count; i++)
        {
            model.Forward(data[i].Display, data[i].Seconds, f);
            for (int c = 0; c < 3; c++) sumSq += (f[c] - data[i].Scan[c]) * (f[c] - data[i].Scan[c]);
            deltaE[i] = ColorMath.DeltaE2000(f, data[i].Scan, o.ScanEncoding);
        }
        var sorted = deltaE.Order().ToArray();
        var byKind = data.Select((m, i) => (m.Kind, deltaE[i])).GroupBy(t => t.Kind)
            .ToDictionary(g => g.Key, g => g.Average(t => t.Item2));
        double rms = Math.Sqrt(sumSq / (3.0 * data.Count));

        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(ci, $"Fitted to {data.Count} patches{(outliers > 0 ? $" ({outliers} outliers left out)" : "")} in {iterations} iterations."));
        sb.AppendLine(string.Create(ci, $"Model against the scans: mean ΔE {deltaE.Average():0.00}, 95% {sorted[(int)(0.95 * (sorted.Length - 1))]:0.00}, worst {sorted[^1]:0.00}; RMS {rms:0.0000} in code values."));
        sb.AppendLine("Mean ΔE by patch type: " + string.Join(", ", byKind.OrderBy(kv => kv.Key).Select(kv => string.Create(ci, $"{kv.Key} {kv.Value:0.00}"))) + ".");
        sb.AppendLine(string.Create(ci, $"Reciprocity exponents (red, green, blue layers): {model.Reciprocity[0]:0.000}, {model.Reciprocity[1]:0.000}, {model.Reciprocity[2]:0.000}. Display glow and flare: {model.Glow:0.00000} of white."));
        var mx = model.ExposureCrosstalk;
        sb.AppendLine(string.Create(ci, $"Exposure crosstalk (red, green, blue layers from each primary): [1, {mx[0]:0.000}, {mx[1]:0.000}] [{mx[2]:0.000}, 1, {mx[3]:0.000}] [{mx[4]:0.000}, {mx[5]:0.000}, 1]."));
        var ax = model.DyeCrosstalk;
        sb.AppendLine(string.Create(ci, $"Dye and scanner crosstalk: [1, {ax[0]:0.000}, {ax[1]:0.000}] [{ax[2]:0.000}, 1, {ax[3]:0.000}] [{ax[4]:0.000}, {ax[5]:0.000}, 1]."));
        sb.AppendLine("Density range per layer: " + string.Join(", ", model.Curves.Select((c, i) =>
            string.Create(ci, $"{"RGB"[i]} {Math.Min(c[0], c[^1]):0.00}–{Math.Max(c[0], c[^1]):0.00}"))) + ".");
        sb.Append(string.Create(ci, $"{unreachable:P0} of all possible target colours are beyond what this stock can reach at the reference time (usually whites brighter than film base or blacks deeper than its maximum density); those are mapped to the nearest reachable colour."));

        return new FitReport(DateTime.Now, data.Count, outliers, iterations, rms, deltaE.Average(),
            sorted[(int)(0.95 * (sorted.Length - 1))], sorted[^1], byKind, unreachable, sb.ToString());
    }

    private static int LevenbergMarquardt(Problem problem, double[] p, bool[] free, int maxIterations,
        IProgress<string>? progress, CancellationToken cancel)
    {
        int n = p.Length;
        var r = problem.Residuals(p);
        double cost = Dot(r, r), lambda = 1e-2;
        var jac = new double[r.Length * n];

        for (int iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancel.ThrowIfCancellationRequested();
            for (int j = 0; j < n; j++)
            {
                if (!free[j])
                {
                    for (int i = 0; i < r.Length; i++) jac[i * n + j] = 0;
                    continue;
                }
                double h = 1e-6 * Math.Max(1, Math.Abs(p[j]));
                double saved = p[j];
                p[j] = saved + h;
                var rj = problem.Residuals(p);
                p[j] = saved;
                for (int i = 0; i < r.Length; i++) jac[i * n + j] = (rj[i] - r[i]) / h;
            }

            var a = new double[n * n];
            var g = new double[n];
            for (int i = 0; i < r.Length; i++)
            {
                int row = i * n;
                for (int x = 0; x < n; x++)
                {
                    double jx = jac[row + x];
                    if (jx == 0) continue;
                    g[x] += jx * r[i];
                    for (int y = x; y < n; y++) a[x * n + y] += jx * jac[row + y];
                }
            }
            for (int x = 0; x < n; x++)
                for (int y = 0; y < x; y++) a[x * n + y] = a[y * n + x];

            while (true)
            {
                var m = (double[])a.Clone();
                var rhs = new double[n];
                for (int x = 0; x < n; x++)
                {
                    m[x * n + x] += lambda * (a[x * n + x] + 1e-9);
                    rhs[x] = -g[x];
                }
                var step = SolveLinear(m, rhs, n);
                var trial = new double[n];
                for (int x = 0; x < n; x++) trial[x] = p[x] + (free[x] ? step[x] : 0);
                var r2 = problem.Residuals(trial);
                double c2 = Dot(r2, r2);
                if (c2 < cost)
                {
                    bool converged = cost - c2 < 1e-9 * cost;
                    Array.Copy(trial, p, n);
                    r = r2;
                    cost = c2;
                    lambda = Math.Max(lambda * 0.3, 1e-12);
                    if (iteration % 10 == 0) progress?.Report($"Fitting the film model… iteration {iteration}");
                    if (converged) return iteration;
                    break;
                }
                lambda *= 10;
                if (lambda > 1e12) return iteration;
            }
        }
        return maxIterations;
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    private static double[] SolveLinear(double[] m, double[] b, int n)
    {
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < n; row++)
                if (Math.Abs(m[row * n + col]) > Math.Abs(m[pivot * n + col])) pivot = row;
            if (pivot != col)
            {
                for (int k = 0; k < n; k++) (m[col * n + k], m[pivot * n + k]) = (m[pivot * n + k], m[col * n + k]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }
            double diag = m[col * n + col];
            if (Math.Abs(diag) < 1e-300) continue;
            for (int row = col + 1; row < n; row++)
            {
                double f = m[row * n + col] / diag;
                if (f == 0) continue;
                for (int k = col; k < n; k++) m[row * n + k] -= f * m[col * n + k];
                b[row] -= f * b[col];
            }
        }
        var x = new double[n];
        for (int row = n - 1; row >= 0; row--)
        {
            double s = b[row];
            for (int k = row + 1; k < n; k++) s -= m[row * n + k] * x[k];
            double diag = m[row * n + row];
            x[row] = Math.Abs(diag) < 1e-300 ? 0 : s / diag;
        }
        return x;
    }

    /// <summary>The data, the fixed knot grid, and the mapping between parameters and a model.</summary>
    private sealed class Problem
    {
        private readonly List<PatchMeasurement> _data;
        private readonly FitOptions _o;
        private readonly int _k;

        public Problem(List<PatchMeasurement> data, FitOptions o, int knots, double? start = null, double? step = null, int? sign = null)
        {
            _data = data;
            _o = o;
            _k = knots;
            if (start is null || step is null || sign is null)
            {
                double lo = double.MaxValue, hi = double.MinValue;
                foreach (var m in data)
                    for (int c = 0; c < 3; c++)
                    {
                        double x = RoughLogExposure(m, c);
                        lo = Math.Min(lo, x);
                        hi = Math.Max(hi, x);
                    }
                KnotStart = lo - 0.05;
                KnotStep = (hi - lo + 0.1) / (knots - 1);
                Sign = EstimateSign();
            }
            else
            {
                KnotStart = start.Value;
                KnotStep = step.Value;
                Sign = sign.Value;
            }
        }

        public double KnotStart { get; }
        public double KnotStep { get; }
        public int Sign { get; }

        private double RoughLogExposure(PatchMeasurement m, int c) =>
            Math.Log10(Math.Pow(Math.Clamp(m.Display[c], 0, 1), _o.DisplayGamma) + 0.001) + Math.Log10(m.Seconds / _o.ReferenceSeconds);

        private double ScanDensity(PatchMeasurement m, int c) =>
            -Math.Log10(Math.Max(ColorMath.Decode(m.Scan[c], _o.ScanEncoding), 1e-4));

        private List<PatchMeasurement> Neutrals()
        {
            var neutral = _data.Where(IsNeutralAtReference(_o)).ToList();
            return neutral.Count >= 4 ? neutral : _data;
        }

        private int EstimateSign()
        {
            var n = Neutrals();
            double mx = n.Average(m => RoughLogExposure(m, 1)), my = n.Average(m => ScanDensity(m, 1));
            double cov = n.Sum(m => (RoughLogExposure(m, 1) - mx) * (ScanDensity(m, 1) - my));
            return cov >= 0 ? 1 : -1;
        }

        public double[] InitialParameters()
        {
            var p = new double[Header + 3 * _k];
            p[6] = Math.Log(0.001);
            p[7] = p[8] = p[9] = 1;
            var neutral = Neutrals();
            for (int c = 0; c < 3; c++)
            {
                var points = neutral.Select(m => (X: RoughLogExposure(m, c), Y: ScanDensity(m, c))).OrderBy(t => t.X).ToList();
                // Make the samples monotone in the expected direction, then read them at the knots.
                for (int i = 1; i < points.Count; i++)
                {
                    double y = Sign > 0 ? Math.Max(points[i].Y, points[i - 1].Y) : Math.Min(points[i].Y, points[i - 1].Y);
                    points[i] = (points[i].X, y);
                }
                var v = new double[_k];
                for (int j = 0; j < _k; j++) v[j] = Interpolate(points, KnotStart + j * KnotStep);
                p[Header + c * _k] = v[0];
                for (int j = 1; j < _k; j++) p[Header + c * _k + j] = Math.Log(Math.Max(Math.Abs(v[j] - v[j - 1]), 1e-4));
            }
            return p;
        }

        private static double Interpolate(List<(double X, double Y)> points, double x)
        {
            if (x <= points[0].X) return points[0].Y;
            if (x >= points[^1].X) return points[^1].Y;
            for (int i = 1; i < points.Count; i++)
            {
                if (x <= points[i].X)
                {
                    double span = points[i].X - points[i - 1].X;
                    double t = span <= 0 ? 0 : (x - points[i - 1].X) / span;
                    return points[i - 1].Y + t * (points[i].Y - points[i - 1].Y);
                }
            }
            return points[^1].Y;
        }

        public FilmModel ToModel(double[] p)
        {
            var curves = new double[3][];
            for (int c = 0; c < 3; c++)
            {
                var v = new double[_k];
                v[0] = p[Header + c * _k];
                for (int j = 1; j < _k; j++) v[j] = v[j - 1] + Sign * Math.Exp(Math.Clamp(p[Header + c * _k + j], -30, 5));
                curves[c] = v;
            }
            return new FilmModel
            {
                DisplayGamma = _o.DisplayGamma,
                ReferenceSeconds = _o.ReferenceSeconds,
                ScanEncoding = _o.ScanEncoding,
                ExposureCrosstalk = p[0..6],
                Glow = Math.Exp(Math.Clamp(p[6], -20, 0)),
                Reciprocity = p[7..10],
                DyeCrosstalk = p[10..16],
                CurveStart = KnotStart,
                CurveStep = KnotStep,
                Curves = curves,
            };
        }

        public double[] Residuals(double[] p)
        {
            var model = ToModel(p);
            var e = model.Eval;
            var r = new double[_data.Count * 3 + 3 * (_k - 2)];
            Span<double> f = stackalloc double[3];
            for (int i = 0; i < _data.Count; i++)
            {
                var m = _data[i];
                e.Forward(m.Display, m.Seconds, f);
                for (int c = 0; c < 3; c++) r[i * 3 + c] = (f[c] - m.Scan[c]) / _o.NoiseCode;
            }
            int o = _data.Count * 3;
            for (int c = 0; c < 3; c++)
                for (int j = 1; j < _k - 1; j++)
                    r[o++] = _o.Smoothing * (p[Header + c * _k + j + 1] - p[Header + c * _k + j]);
            return r;
        }
    }
}
