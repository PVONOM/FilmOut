namespace FilmOut.Core;

/// <summary>
/// The colour of an area of a scan, as film grain averages out to the eye.
/// </summary>
/// <param name="Code">Per-channel average, in the scan's code values.</param>
/// <param name="PixelSpread">Per-channel pixel-to-pixel scatter (robust standard deviation), mostly grain.</param>
/// <param name="Unevenness">The largest difference between a ninth of the area and the whole.</param>
/// <param name="UnevenLimit">How large that difference may be from grain alone.</param>
internal readonly record struct AreaResult(double[] Code, double[] PixelSpread, double Unevenness, double UnevenLimit, int Samples)
{
    /// <summary>Uneven beyond what grain explains: dust, a scratch, a hair, or flare.</summary>
    public bool Uneven => Unevenness > UnevenLimit;
}

/// <summary>
/// Measures areas of a scan without being misled by grain. Film grain is pixel-scale variation
/// that averages away over an area, which is exactly what the eye, a projector or a print does.
/// So an area is sampled densely (about one sample per scan pixel), converted to linear light, and
/// averaged, after trimming the most extreme 2% at each end so a dust speck or scratch can't pull
/// the result. Averaging linear light rather than code values matters: grain makes the spread of
/// values lopsided, and a median or code-value average would land slightly off the true colour.
/// </summary>
internal static class AreaMeasure
{
    private const double Trim = 0.02;

    /// <summary>Returns null if any part of the area lies outside the scan or too near its edge.</summary>
    public static AreaResult? Measure(ReadOnlySpan<ushort> pixels, int width, int height, double[] homography, int factor,
        int margin, ChartGeometry.Rect r, SourceEncoding encoding, int maxPerAxis = 160)
    {
        Span<double> cx = stackalloc double[4], cy = stackalloc double[4];
        double[] us = [r.U0, r.U1, r.U1, r.U0], vs = [r.V0, r.V0, r.V1, r.V1];
        for (int k = 0; k < 4; k++)
        {
            FlatFieldBuilder.Project(homography, us[k], vs[k], out double x, out double y);
            cx[k] = x * factor;
            cy[k] = y * factor;
            if (cx[k] < margin || cy[k] < margin || cx[k] >= width - margin || cy[k] >= height - margin) return null;
        }
        double sideU = Math.Max(Dist(cx, cy, 0, 1), Dist(cx, cy, 3, 2));
        double sideV = Math.Max(Dist(cx, cy, 0, 3), Dist(cx, cy, 1, 2));
        int nu = Math.Clamp((int)Math.Ceiling(sideU), 6, maxPerAxis), nv = Math.Clamp((int)Math.Ceiling(sideV), 6, maxPerAxis);
        int n = nu * nv;

        var table = ColorMath.DecodeTable(encoding);
        var linear = new float[3][];
        var code = new float[3][];
        for (int c = 0; c < 3; c++)
        {
            linear[c] = new float[n];
            code[c] = new float[n];
        }
        var blockSum = new double[3, 9];
        var blockCount = new int[9];

        int k2 = 0;
        for (int j = 0; j < nv; j++)
        {
            double v = r.V0 + (r.V1 - r.V0) * (j + 0.5) / nv;
            int bj = j * 3 / nv;
            for (int i = 0; i < nu; i++, k2++)
            {
                double u = r.U0 + (r.U1 - r.U0) * (i + 0.5) / nu;
                FlatFieldBuilder.Project(homography, u, v, out double x, out double y);
                int px = Math.Clamp((int)(x * factor), 0, width - 1), py = Math.Clamp((int)(y * factor), 0, height - 1);
                int index = (py * width + px) * 4;
                int block = bj * 3 + i * 3 / nu;
                blockCount[block]++;
                for (int c = 0; c < 3; c++)
                {
                    ushort raw = pixels[index + c];
                    float l = table[raw];
                    linear[c][k2] = l;
                    code[c][k2] = raw / 65535f;
                    blockSum[c, block] += l;
                }
            }
        }

        var mean = new double[3];
        var spread = new double[3];
        int trim = (int)(Trim * n);
        for (int c = 0; c < 3; c++)
        {
            var sorted = (float[])linear[c].Clone();
            Array.Sort(sorted);
            double sum = 0;
            for (int i = trim; i < n - trim; i++) sum += sorted[i];
            mean[c] = ColorMath.Encode(sum / (n - 2 * trim), encoding);

            var codes = code[c];
            Array.Sort(codes);
            float median = codes[n / 2];
            for (int i = 0; i < n; i++) codes[i] = Math.Abs(codes[i] - median);
            Array.Sort(codes);
            spread[c] = 1.4826 * codes[n / 2];
        }

        double unevenness = 0;
        for (int b = 0; b < 9; b++)
        {
            if (blockCount[b] == 0) continue;
            for (int c = 0; c < 3; c++)
                unevenness = Math.Max(unevenness, Math.Abs(ColorMath.Encode(blockSum[c, b] / blockCount[b], encoding) - mean[c]));
        }
        // A ninth of the area averages n/9 samples. Grain clumps across neighbouring pixels, so allow
        // twice the independent-sample figure, and five of those before calling it uneven.
        double limit = Math.Max(0.01, 5 * 2 * spread.Max() / Math.Sqrt(Math.Max(1, n / 9.0)));
        return new AreaResult(mean, spread, unevenness, limit, n);
    }

    private static double Dist(Span<double> x, Span<double> y, int a, int b) =>
        Math.Sqrt((x[a] - x[b]) * (x[a] - x[b]) + (y[a] - y[b]) * (y[a] - y[b]));
}
