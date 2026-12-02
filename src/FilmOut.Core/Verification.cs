using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace FilmOut.Core;

/// <summary>One example image in a verification job.</summary>
public sealed class VerificationImage
{
    public int Frame { get; set; }
    public string Name { get; set; } = "";
    public string? SourcePath { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int TileColumns { get; set; }
    public int TileRows { get; set; }
    /// <summary>
    /// The wanted scan colour of each tile (red, green, blue; tiles row by row), worked out from the
    /// original when the job was made, so the original isn't needed when reading. −1 marks tiles that
    /// aren't flat enough in the original to compare.
    /// </summary>
    public List<float> Targets { get; set; } = [];
}

public sealed record VerificationSample(int Frame, int Tile, double[] Target, double[] Measured);

public sealed record VerificationReport(
    DateTime Read,
    int Frames,
    int Areas,
    double MeanDeltaE,
    double P95DeltaE,
    double MaxDeltaE,
    double MeanDeltaL,
    double MeanDeltaA,
    double MeanDeltaB,
    string Summary);

/// <summary>A set of example images shot through a profile and scanned, to check and refine it.</summary>
public sealed class VerificationSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public string? Folder { get; set; }
    /// <summary>Frame size, markers, frame numbers and display times (no patches).</summary>
    public ChartSet Layout { get; set; } = new();
    public List<VerificationImage> Images { get; set; } = [];
    public StationSnapshot Station { get; set; } = new();
    /// <summary>Which conversion the frames were made with; a refinement only uses sessions of the current one.</summary>
    public string LutFingerprint { get; set; } = "";
    public VerificationReport? Report { get; set; }

    [JsonIgnore] public List<VerificationSample> Samples { get; set; } = [];
    [JsonIgnore] public int FramesRead => Samples.Select(s => s.Frame).Distinct().Count();

    [JsonIgnore]
    public string Status
    {
        get
        {
            int read = FramesRead, total = Images.Count;
            string state = read == 0 ? $"Waiting for scans of {total} frames" : read < total ? $"{read} of {total} frames read" : $"All {total} frames read";
            return Report is { } r ? string.Create(CultureInfo.InvariantCulture, $"{state}; mean ΔE {r.MeanDeltaE:0.00}") : state;
        }
    }

    public void AddReadings(IEnumerable<VerificationSample> readings)
    {
        var list = readings.ToList();
        var frames = list.Select(s => s.Frame).ToHashSet();
        Samples.RemoveAll(s => frames.Contains(s.Frame));
        Samples.AddRange(list);
    }
}

public sealed class RefinementInfo
{
    public DateTime Applied { get; set; }
    public int Rounds { get; set; }
    public int Areas { get; set; }
    public List<Guid> Sessions { get; set; } = [];
}

public sealed record VerificationReading(int? Frame, IReadOnlyList<VerificationSample> Samples, IReadOnlyList<string> Warnings,
    ushort[]? DifferenceMap, int MapWidth, int MapHeight);

/// <summary>
/// Checking a profile against your own images, without being misled by film grain.
///
/// Comparison is never pixel by pixel. Each image is divided into tiles about a thirtieth of its
/// shorter side, and only tiles that are flat in the original (and well away from edges) are used.
/// The original's colour is averaged over the tile when the job is made; the scan is averaged over
/// the middle of the same tile, in linear light with extremes trimmed, when it's read. Grain, which
/// varies pixel to pixel, averages away; the systematic colour and brightness of each area remains.
/// A refinement is a smooth correction fitted to those area averages, never to pixels.
/// </summary>
public static class Verification
{
    public const int TilesAcrossShortSide = 30;
    /// <summary>Tiles whose original varies more than this (code-value standard deviation) aren't compared.</summary>
    public const double FlatnessLimit = 0.02;
    /// <summary>How far, in code values, a refinement spreads each measured difference to nearby colours.</summary>
    public const double KernelSigma = 0.08;
    /// <summary>Pulls the correction toward zero where few areas were measured.</summary>
    public const double Prior = 1.0;

    public static ChartSet Layout(ChartDesignOptions o, GateRect gate, int frames)
    {
        if (o.Problem() is { } problem) throw new ArgumentException(problem);
        if (frames < 1 || frames > 255) throw new ArgumentException("A verification job holds 1 to 255 images.");
        var layout = new ChartSet
        {
            Version = 2,
            Columns = 1,
            Rows = 1,
            ImageWidth = o.HorizontalResolution,
            ImageHeight = o.VerticalResolution,
            Gate = gate,
            ReferenceSeconds = o.ReferenceSeconds,
            DisplayGamma = o.DisplayGamma,
            BackgroundCode = Math.Round(Math.Pow(0.18, 1 / o.DisplayGamma) * 65535) / 65535,
        };
        for (int i = 1; i <= frames; i++)
            layout.Frames.Add(new ChartFrame { Number = i, Seconds = o.ReferenceSeconds, Purpose = "verification" });
        return layout;
    }

    /// <summary>The image's place in the frame: fitted, centred, inside the area a chart's patches would use.</summary>
    public static ChartGeometry.Rect ImageArea(ChartSet layout, int imageWidth, int imageHeight)
    {
        var grid = ChartGeometry.Grid(layout);
        var (w, h) = ChartGeometry.FrameSize(layout);
        double gw = (grid.U1 - grid.U0) * w, gh = (grid.V1 - grid.V0) * h;
        double scale = Math.Min(gw / imageWidth, gh / imageHeight);
        double aw = imageWidth * scale / w, ah = imageHeight * scale / h;
        double cu = (grid.U0 + grid.U1) / 2, cv = (grid.V0 + grid.V1) / 2;
        return new ChartGeometry.Rect(cu - aw / 2, cv - ah / 2, cu + aw / 2, cv + ah / 2);
    }

    private static ChartGeometry.Rect Tile(ChartGeometry.Rect area, int columns, int rows, int index)
    {
        int i = index % columns, j = index / columns;
        double tw = (area.U1 - area.U0) / columns, th = (area.V1 - area.V0) / rows;
        return new ChartGeometry.Rect(area.U0 + i * tw, area.V0 + j * th, area.U0 + (i + 1) * tw, area.V0 + (j + 1) * th);
    }

    /// <summary>
    /// Makes one verification frame: the example image converted through the film stock's LUT (as
    /// display values), surrounded by the chart markers and frame number. Also works out the wanted
    /// colour of every flat tile.
    /// </summary>
    public static (ushort[] Pixels, VerificationImage Info) Compose(ChartSet layout, ChartFrame frame, byte[] sourceRgba64,
        int sourceWidth, int sourceHeight, SourceEncoding sourceEncoding, StockLut lut, string name, string? path)
    {
        var source = MemoryMarshal.Cast<byte, ushort>(sourceRgba64.AsSpan());
        var pixels = ChartRenderer.Render(layout, frame);
        var (width, height) = ChartRenderer.ImageSize(layout);
        var area = ImageArea(layout, sourceWidth, sourceHeight);
        var linear = ColorMath.DecodeTable(sourceEncoding);

        int x0 = (int)Math.Round(area.U0 * width), x1 = (int)Math.Round(area.U1 * width);
        int y0 = (int)Math.Round(area.V0 * height), y1 = (int)Math.Round(area.V1 * height);
        double sx = (double)sourceWidth / Math.Max(1, x1 - x0), sy = (double)sourceHeight / Math.Max(1, y1 - y0);
        int box = Math.Max(1, (int)Math.Floor(Math.Min(sx, sy))); // average source pixels when shrinking
        Span<double> rgb = stackalloc double[3], display = stackalloc double[3];

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                double fx = (x - x0 + 0.5) * sx - 0.5, fy = (y - y0 + 0.5) * sy - 0.5;
                if (box > 1) SampleBox(source, sourceWidth, sourceHeight, linear, fx, fy, box, rgb);
                else SampleBilinear(source, sourceWidth, sourceHeight, linear, fx, fy, rgb);
                for (int c = 0; c < 3; c++) rgb[c] = ColorMath.Encode(rgb[c], lut.Encoding);
                ApplyLut(lut.Rgb, lut.Size, rgb, display);
                int i = (y * width + x) * 3;
                for (int c = 0; c < 3; c++) pixels[i + c] = (ushort)Math.Round(Math.Clamp(display[c], 0, 1) * 65535);
            }
        }

        // Tile targets, from the original at full resolution.
        double tileSize = Math.Min(x1 - x0, y1 - y0) / (double)TilesAcrossShortSide;
        int columns = Math.Max(1, (int)Math.Round((x1 - x0) / tileSize)), rows = Math.Max(1, (int)Math.Round((y1 - y0) / tileSize));
        var targets = new List<float>(columns * rows * 3);
        var scanCode = new float[65536];
        for (int v = 0; v < scanCode.Length; v++) scanCode[v] = (float)ColorMath.Encode(linear[v], lut.Encoding);
        for (int t = 0; t < columns * rows; t++)
        {
            int i = t % columns, j = t / columns;
            double tx0 = (double)i / columns * sourceWidth, tx1 = (double)(i + 1) / columns * sourceWidth;
            double ty0 = (double)j / rows * sourceHeight, ty1 = (double)(j + 1) / rows * sourceHeight;
            double ex = (tx1 - tx0) * 0.25, ey = (ty1 - ty0) * 0.25; // flatness is judged a quarter-tile beyond the tile
            if (!IsFlat(source, sourceWidth, sourceHeight, scanCode, tx0 - ex, ty0 - ey, tx1 + ex, ty1 + ey))
            {
                targets.AddRange([-1f, -1f, -1f]);
                continue;
            }
            var mean = MeanLinear(source, sourceWidth, sourceHeight, linear, tx0, ty0, tx1, ty1);
            for (int c = 0; c < 3; c++) targets.Add((float)ColorMath.Encode(mean[c], lut.Encoding));
        }

        return (pixels, new VerificationImage
        {
            Frame = frame.Number,
            Name = name,
            SourcePath = path,
            Width = sourceWidth,
            Height = sourceHeight,
            TileColumns = columns,
            TileRows = rows,
            Targets = targets,
        });
    }

    /// <summary>Measures every flat tile of a scanned verification frame.</summary>
    public static VerificationReading Read(byte[] rgba64, int width, int height, VerificationSession session, CaptureMedium medium,
        SourceEncoding scanEncoding, string sourceName, int? frameFromOrder)
    {
        var at = ChartReader.Locate(rgba64, width, height, session.Layout, medium, scanEncoding, sourceName, frameFromOrder);
        var warnings = at.Warnings;
        var image = session.Images.FirstOrDefault(i => i.Frame == at.FrameNumber);
        if (image is null)
            return new VerificationReading(at.FrameNumber, [], [.. warnings, $"{sourceName}: no frame {at.FrameNumber} in this verification job."], null, 0, 0);

        ReadOnlySpan<ushort> pixels = MemoryMarshal.Cast<byte, ushort>(rgba64.AsSpan());
        var area = ImageArea(session.Layout, image.Width, image.Height);
        int tiles = image.TileColumns * image.TileRows;
        var samples = new List<VerificationSample>();
        var deltaE = new double[tiles];
        Array.Fill(deltaE, double.NaN);
        int skipped = 0, uneven = 0;
        for (int t = 0; t < tiles; t++)
        {
            if (image.Targets[t * 3] < 0) continue;
            var measured = AreaMeasure.Measure(pixels, width, height, at.Homography, at.Factor, at.Margin,
                Tile(area, image.TileColumns, image.TileRows, t).Shrink(0.2), scanEncoding, maxPerAxis: 96);
            if (measured is not { } m)
            {
                skipped++;
                deltaE[t] = -1;
                continue;
            }
            if (m.Uneven)
            {
                uneven++;
                continue; // dust or a scratch in this area; there are plenty of others
            }
            double[] target = [image.Targets[t * 3], image.Targets[t * 3 + 1], image.Targets[t * 3 + 2]];
            samples.Add(new VerificationSample(image.Frame, t, target, m.Code));
            deltaE[t] = ColorMath.DeltaE2000(m.Code, target, scanEncoding);
        }
        if (skipped > 0) warnings.Add($"{sourceName}: {skipped} area(s) fell outside the scan and were skipped.");
        if (uneven > 0) warnings.Add($"{sourceName}: {uneven} area(s) had dust or scratches and were left out.");

        var (map, mapWidth, mapHeight) = DifferenceMap(deltaE, image.TileColumns, image.TileRows);
        return new VerificationReading(image.Frame, samples, warnings, map, mapWidth, mapHeight);
    }

    /// <summary>
    /// A picture of where the scan differs from the original: grey within 1 ΔE, then yellow, orange
    /// and red at 2, 3 and 5. Dark tiles weren't compared (detail in the original, or outside the scan).
    /// </summary>
    private static (ushort[] Pixels, int Width, int Height) DifferenceMap(double[] deltaE, int columns, int rows)
    {
        int block = Math.Clamp(1600 / Math.Max(columns, rows), 2, 24);
        int w = columns * block, h = rows * block;
        var pixels = new ushort[w * h * 3];
        for (int t = 0; t < deltaE.Length; t++)
        {
            double d = deltaE[t];
            (double r, double g, double b) colour =
                double.IsNaN(d) ? (0.10, 0.10, 0.10)
                : d < 0 ? (0.03, 0.03, 0.03)
                : d < 1 ? (0.32, 0.32, 0.32)
                : d < 2 ? (0.55, 0.52, 0.30)
                : d < 3 ? (0.85, 0.72, 0.20)
                : d < 5 ? (0.92, 0.45, 0.15)
                : (0.92, 0.15, 0.10);
            int i0 = t % columns * block, j0 = t / columns * block;
            for (int y = j0; y < j0 + block; y++)
                for (int x = i0; x < i0 + block; x++)
                {
                    // A thin gap between tiles keeps them readable.
                    bool edge = x == i0 + block - 1 || y == j0 + block - 1;
                    int k = (y * w + x) * 3;
                    pixels[k] = (ushort)((edge ? 0.06 : colour.r) * 65535);
                    pixels[k + 1] = (ushort)((edge ? 0.06 : colour.g) * 65535);
                    pixels[k + 2] = (ushort)((edge ? 0.06 : colour.b) * 65535);
                }
        }
        return (pixels, w, h);
    }

    public static VerificationReport Summarize(IReadOnlyList<VerificationSample> samples, SourceEncoding encoding, int frames)
    {
        var ci = CultureInfo.InvariantCulture;
        if (samples.Count == 0)
            return new VerificationReport(DateTime.Now, frames, 0, 0, 0, 0, 0, 0, 0,
                "No flat areas could be compared. Use example images with some areas of even colour (skies, walls, skin, backgrounds).");

        var deltaE = new double[samples.Count];
        double dl = 0, da = 0, db = 0;
        var bands = new (double Sum, int Count)[3];
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var target = ColorMath.ToLab(s.Target[0], s.Target[1], s.Target[2], encoding);
            var measured = ColorMath.ToLab(s.Measured[0], s.Measured[1], s.Measured[2], encoding);
            deltaE[i] = ColorMath.DeltaE2000(target, measured);
            dl += measured.L - target.L;
            da += measured.A - target.A;
            db += measured.B - target.B;
            int band = target.L < 30 ? 0 : target.L < 70 ? 1 : 2;
            bands[band] = (bands[band].Sum + measured.L - target.L, bands[band].Count + 1);
        }
        int n = samples.Count;
        dl /= n; da /= n; db /= n;
        var sorted = deltaE.Order().ToArray();
        double mean = deltaE.Average(), p95 = sorted[(int)(0.95 * (n - 1))], max = sorted[^1];

        string Direction(double v, string plus, string minus) => Math.Abs(v) < 0.3 ? "" : string.Create(ci, $"{Math.Abs(v):0.0} {(v > 0 ? plus : minus)}");
        var shifts = new[]
        {
            Direction(dl, "L* lighter", "L* darker"),
            Direction(da, "a* toward magenta", "a* toward green"),
            Direction(db, "b* toward yellow", "b* toward blue"),
        }.Where(t => t.Length > 0).ToList();
        string[] names = ["shadows", "midtones", "highlights"];
        var toneParts = bands.Select((b, i) => b.Count < 5 ? null : string.Create(ci, $"{names[i]} {b.Sum / b.Count:+0.0;-0.0;0.0}"))
            .OfType<string>().ToList();

        var sb = new StringBuilder();
        sb.Append(string.Create(ci, $"Compared {n} flat areas in {frames} frame(s), each averaged over many scan pixels so grain doesn't count. "));
        sb.Append(string.Create(ci, $"Scans against the originals: mean ΔE {mean:0.00}, 95% {p95:0.00}, worst {max:0.00}. "));
        sb.Append(shifts.Count == 0
            ? "No overall colour or brightness shift. "
            : "Overall the scans come out " + string.Join(", ", shifts) + " than the originals. ");
        if (toneParts.Count > 0) sb.Append("Lightness difference (L*) by tone: " + string.Join(", ", toneParts) + ". ");
        sb.Append(mean < 1.5
            ? "That's a close match."
            : "Apply refinement to correct the systematic part, then shoot a new verification job to confirm. The difference maps show where the errors are; a pattern across the frame rather than by colour points to the flat field instead.");
        return new VerificationReport(DateTime.Now, frames, n, mean, p95, max, dl, da, db, sb.ToString());
    }

    /// <summary>
    /// Adjusts a conversion LUT so the measured differences cancel. Each measured area says "this wanted
    /// colour came out as that"; the differences are spread smoothly over nearby colours (a Gaussian of
    /// <see cref="KernelSigma"/> in code values), pulled toward zero where data is thin, and the LUT is
    /// then made to aim that much the other way. Colours far from anything measured are left alone.
    /// </summary>
    public static float[] Refine(float[] lut, int size, IReadOnlyList<VerificationSample> samples)
    {
        const int Bins = 17;
        int cells = Bins * Bins * Bins;
        var sums = new double[3][] { new double[cells], new double[cells], new double[cells] };
        var counts = new double[cells];
        foreach (var s in samples)
        {
            int Index(double v) => Math.Clamp((int)Math.Round(v * (Bins - 1)), 0, Bins - 1);
            int cell = (Index(s.Target[2]) * Bins + Index(s.Target[1])) * Bins + Index(s.Target[0]);
            for (int c = 0; c < 3; c++) sums[c][cell] += s.Measured[c] - s.Target[c];
            counts[cell]++;
        }

        double sigmaBins = KernelSigma * (Bins - 1);
        foreach (var grid in sums.Append(counts)) Smooth3(grid, Bins, sigmaBins);
        var field = new double[3][];
        for (int c = 0; c < 3; c++)
        {
            field[c] = new double[cells];
            for (int k = 0; k < cells; k++) field[c][k] = sums[c][k] / (counts[k] + Prior);
        }

        var refined = new float[lut.Length];
        Span<double> target = stackalloc double[3], residual = stackalloc double[3], aimed = stackalloc double[3], output = stackalloc double[3];
        for (int b = 0; b < size; b++)
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                {
                    target[0] = r / (size - 1.0);
                    target[1] = g / (size - 1.0);
                    target[2] = b / (size - 1.0);
                    for (int c = 0; c < 3; c++) residual[c] = Trilinear(field[c], Bins, target);
                    for (int c = 0; c < 3; c++) aimed[c] = Math.Clamp(target[c] - residual[c], 0, 1);
                    ApplyLut(lut, size, aimed, output);
                    int i = ((b * size + g) * size + r) * 3;
                    for (int c = 0; c < 3; c++) refined[i + c] = (float)output[c];
                }
        return refined;
    }

    /// <summary>A short, stable identifier for a LUT's contents.</summary>
    public static string Fingerprint(float[] lut)
    {
        ulong hash = 14695981039346656037;
        foreach (float v in lut)
        {
            hash ^= (uint)BitConverter.SingleToInt32Bits(v);
            hash *= 1099511628211;
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    // ---- Helpers --------------------------------------------------------------------------------

    /// <summary>Trilinear interpolation in a LUT laid out red fastest, with input in 0–1.</summary>
    internal static void ApplyLut(float[] lut, int n, ReadOnlySpan<double> input, Span<double> output)
    {
        double fr = Math.Clamp(input[0], 0, 1) * (n - 1), fg = Math.Clamp(input[1], 0, 1) * (n - 1), fb = Math.Clamp(input[2], 0, 1) * (n - 1);
        int r0 = Math.Min((int)fr, n - 2), g0 = Math.Min((int)fg, n - 2), b0 = Math.Min((int)fb, n - 2);
        double dr = fr - r0, dg = fg - g0, db = fb - b0;
        for (int c = 0; c < 3; c++)
        {
            double V(int r, int g, int b) => lut[((b * n + g) * n + r) * 3 + c];
            double c00 = V(r0, g0, b0) * (1 - dr) + V(r0 + 1, g0, b0) * dr;
            double c10 = V(r0, g0 + 1, b0) * (1 - dr) + V(r0 + 1, g0 + 1, b0) * dr;
            double c01 = V(r0, g0, b0 + 1) * (1 - dr) + V(r0 + 1, g0, b0 + 1) * dr;
            double c11 = V(r0, g0 + 1, b0 + 1) * (1 - dr) + V(r0 + 1, g0 + 1, b0 + 1) * dr;
            output[c] = (c00 * (1 - dg) + c10 * dg) * (1 - db) + (c01 * (1 - dg) + c11 * dg) * db;
        }
    }

    private static double Trilinear(double[] grid, int n, ReadOnlySpan<double> p)
    {
        double fx = p[0] * (n - 1), fy = p[1] * (n - 1), fz = p[2] * (n - 1);
        int x0 = Math.Min((int)fx, n - 2), y0 = Math.Min((int)fy, n - 2), z0 = Math.Min((int)fz, n - 2);
        double dx = fx - x0, dy = fy - y0, dz = fz - z0;
        double V(int x, int y, int z) => grid[(z * n + y) * n + x];
        double c00 = V(x0, y0, z0) * (1 - dx) + V(x0 + 1, y0, z0) * dx;
        double c10 = V(x0, y0 + 1, z0) * (1 - dx) + V(x0 + 1, y0 + 1, z0) * dx;
        double c01 = V(x0, y0, z0 + 1) * (1 - dx) + V(x0 + 1, y0, z0 + 1) * dx;
        double c11 = V(x0, y0 + 1, z0 + 1) * (1 - dx) + V(x0 + 1, y0 + 1, z0 + 1) * dx;
        return (c00 * (1 - dy) + c10 * dy) * (1 - dz) + (c01 * (1 - dy) + c11 * dy) * dz;
    }

    /// <summary>Separable Gaussian with unit peak (a sum of weights, not an average) on an n³ grid.</summary>
    private static void Smooth3(double[] grid, int n, double sigma)
    {
        int radius = (int)Math.Ceiling(3 * sigma);
        var kernel = Enumerable.Range(-radius, 2 * radius + 1).Select(d => Math.Exp(-d * d / (2 * sigma * sigma))).ToArray();
        var temp = new double[grid.Length];
        for (int axis = 0; axis < 3; axis++)
        {
            int stride = axis == 0 ? 1 : axis == 1 ? n : n * n;
            for (int k = 0; k < grid.Length; k++)
            {
                int coordinate = k / stride % n;
                double sum = 0;
                for (int d = -radius; d <= radius; d++)
                {
                    int q = coordinate + d;
                    if (q < 0 || q >= n) continue;
                    sum += kernel[d + radius] * grid[k + d * stride];
                }
                temp[k] = sum;
            }
            Array.Copy(temp, grid, grid.Length);
        }
    }

    private static void SampleBilinear(ReadOnlySpan<ushort> src, int w, int h, float[] linear, double fx, double fy, Span<double> rgb)
    {
        fx = Math.Clamp(fx, 0, w - 1);
        fy = Math.Clamp(fy, 0, h - 1);
        int x0 = Math.Min((int)fx, Math.Max(0, w - 2)), y0 = Math.Min((int)fy, Math.Max(0, h - 2));
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        double ax = fx - x0, ay = fy - y0;
        for (int c = 0; c < 3; c++)
        {
            double v00 = linear[src[(y0 * w + x0) * 4 + c]], v10 = linear[src[(y0 * w + x1) * 4 + c]];
            double v01 = linear[src[(y1 * w + x0) * 4 + c]], v11 = linear[src[(y1 * w + x1) * 4 + c]];
            rgb[c] = (v00 * (1 - ax) + v10 * ax) * (1 - ay) + (v01 * (1 - ax) + v11 * ax) * ay;
        }
    }

    private static void SampleBox(ReadOnlySpan<ushort> src, int w, int h, float[] linear, double fx, double fy, int box, Span<double> rgb)
    {
        int xs = Math.Clamp((int)Math.Round(fx - box / 2.0 + 0.5), 0, Math.Max(0, w - box));
        int ys = Math.Clamp((int)Math.Round(fy - box / 2.0 + 0.5), 0, Math.Max(0, h - box));
        double r = 0, g = 0, b = 0;
        for (int y = ys; y < ys + box && y < h; y++)
            for (int x = xs; x < xs + box && x < w; x++)
            {
                int i = (y * w + x) * 4;
                r += linear[src[i]];
                g += linear[src[i + 1]];
                b += linear[src[i + 2]];
            }
        double count = box * box;
        rgb[0] = r / count;
        rgb[1] = g / count;
        rgb[2] = b / count;
    }

    /// <summary>Samples at most about 64 × 64 points of a region; enough for a mean and a spread.</summary>
    private static (int X0, int Y0, int X1, int Y1, int Step) Region(int w, int h, double x0, double y0, double x1, double y1)
    {
        int ix0 = Math.Clamp((int)Math.Floor(x0), 0, w - 1), iy0 = Math.Clamp((int)Math.Floor(y0), 0, h - 1);
        int ix1 = Math.Clamp((int)Math.Ceiling(x1), ix0 + 1, w), iy1 = Math.Clamp((int)Math.Ceiling(y1), iy0 + 1, h);
        int step = Math.Max(1, Math.Max(ix1 - ix0, iy1 - iy0) / 64);
        return (ix0, iy0, ix1, iy1, step);
    }

    private static bool IsFlat(ReadOnlySpan<ushort> src, int w, int h, float[] code, double x0, double y0, double x1, double y1)
    {
        var (ax, ay, bx, by, step) = Region(w, h, x0, y0, x1, y1);
        Span<double> sum = stackalloc double[3], sumSq = stackalloc double[3];
        int n = 0;
        for (int y = ay; y < by; y += step)
            for (int x = ax; x < bx; x += step)
            {
                int i = (y * w + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    double v = code[src[i + c]];
                    sum[c] += v;
                    sumSq[c] += v * v;
                }
                n++;
            }
        if (n < 4) return false;
        for (int c = 0; c < 3; c++)
        {
            double mean = sum[c] / n, variance = sumSq[c] / n - mean * mean;
            if (Math.Sqrt(Math.Max(variance, 0)) > FlatnessLimit) return false;
        }
        return true;
    }

    private static double[] MeanLinear(ReadOnlySpan<ushort> src, int w, int h, float[] linear, double x0, double y0, double x1, double y1)
    {
        var (ax, ay, bx, by, step) = Region(w, h, x0, y0, x1, y1);
        double r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = ay; y < by; y += step)
            for (int x = ax; x < bx; x += step)
            {
                int i = (y * w + x) * 4;
                r += linear[src[i]];
                g += linear[src[i + 1]];
                b += linear[src[i + 2]];
                n++;
            }
        return [r / n, g / n, b / n];
    }
}
