using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace FilmOut.Core;

public sealed class ChartPatch
{
    /// <summary>neutral, red, green, blue, mixed or anchor.</summary>
    public string Kind { get; set; } = "mixed";
    /// <summary>Display code values (0–1), quantised to 16 bits as written to the chart image.</summary>
    public double[] Display { get; set; } = [0, 0, 0];
}

public sealed class ChartFrame
{
    /// <summary>Frame number, 1–255, also printed on the chart as a code.</summary>
    public int Number { get; set; }
    public double Seconds { get; set; }
    public string Purpose { get; set; } = "main";
    /// <summary>One entry per grid slot, row by row; null slots are left as background.</summary>
    public List<ChartPatch?> Slots { get; set; } = [];
}

public sealed class ChartSet
{
    /// <summary>
    /// 1: the original layout, sized to the camera gate, with markers near the edges.
    /// 2: any aspect ratio and resolution, with six markers set in from the edges so scans can be cropped.
    /// </summary>
    public int Version { get; set; } = 2;
    public int Columns { get; set; } = 12;
    public int Rows { get; set; } = 7;
    /// <summary>Version 2: the chart image size in pixels.</summary>
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    /// <summary>The camera gate when the charts were made. Version 1 charts were laid out on it.</summary>
    public GateRect Gate { get; set; } = new(0, 0, 1920, 1080);
    public double ReferenceSeconds { get; set; } = 1;
    public double DisplayGamma { get; set; } = 2.2;
    public double BackgroundCode { get; set; }
    public List<ChartFrame> Frames { get; set; } = [];

    [JsonIgnore]
    public string AspectText => ChartDesignOptions.DescribeAspect(ChartGeometry.FrameSize(this).W, ChartGeometry.FrameSize(this).H);
}

public sealed class ChartDesignOptions
{
    public double ReferenceSeconds { get; set; } = 1.0;
    /// <summary>Extra neutral-wedge frames at these multiples of the reference time, to measure reciprocity.</summary>
    public double[] ReciprocityFactors { get; set; } = [0.25, 0.5, 2, 4];
    /// <summary>Each frame is shot this many times; repeats average out grain and processing variation.</summary>
    public int Repeats { get; set; } = 2;
    public double DisplayGamma { get; set; } = 2.2;
    /// <summary>Aspect ratio as horizontal : vertical, e.g. 16 : 9 or 1.85 : 1.</summary>
    public double AspectWidth { get; set; } = 16;
    public double AspectHeight { get; set; } = 9;
    public int HorizontalResolution { get; set; } = 1920;

    public const int MinResolution = 256;
    public const int MaxResolution = 16384;

    public int VerticalResolution => (int)Math.Round(HorizontalResolution * AspectHeight / AspectWidth);

    /// <summary>Why these options can't be used, or null if they can.</summary>
    public string? Problem()
    {
        if (!(AspectWidth > 0) || !(AspectHeight > 0)) return "Enter the aspect ratio as two positive numbers, such as 16:9 or 1.85:1.";
        double ratio = AspectWidth / AspectHeight;
        if (ratio < 0.2 || ratio > 5) return "The aspect ratio must be between 1:5 and 5:1.";
        if (HorizontalResolution < MinResolution || HorizontalResolution > MaxResolution)
            return $"The horizontal resolution must be between {MinResolution} and {MaxResolution} pixels.";
        if (VerticalResolution < 128 || VerticalResolution > MaxResolution)
            return $"That makes the chart {VerticalResolution} pixels tall; it must be between 128 and {MaxResolution}.";
        if (!(ReferenceSeconds > 0)) return "Enter the reference time in seconds.";
        return null;
    }

    /// <summary>Parses "16:9", "1.85:1", "4/3" or a single number such as "2.39" (meaning 2.39:1).</summary>
    public static bool TryParseAspect(string text, out double width, out double height)
    {
        width = height = 0;
        var parts = text.Split(new[] { ':', '/' }, StringSplitOptions.TrimEntries);
        var ci = CultureInfo.InvariantCulture;
        if (parts.Length == 1)
        {
            height = 1;
            return double.TryParse(parts[0], NumberStyles.Float, ci, out width) && width > 0;
        }
        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, ci, out width)
            && double.TryParse(parts[1], NumberStyles.Float, ci, out height)
            && width > 0 && height > 0;
    }

    /// <summary>"16:9" for whole-number ratios with small terms, otherwise "1.85:1".</summary>
    public static string DescribeAspect(double width, double height)
    {
        if (width == Math.Round(width) && height == Math.Round(height) && width > 0 && height > 0)
        {
            long a = (long)width, b = (long)height;
            long g = Gcd(a, b);
            if (a / g <= 64 && b / g <= 64) return $"{a / g}:{b / g}";
        }
        double r = width / height;
        return r >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{r:0.###}:1") : string.Create(CultureInfo.InvariantCulture, $"1:{1 / r:0.###}");

        static long Gcd(long x, long y) => y == 0 ? x : Gcd(y, x % y);
    }
}

public sealed record ChartPlan(
    int Width,
    int Height,
    int Columns,
    int Rows,
    int PatchesPerFrame,
    int MainFrames,
    int ReciprocityFrames,
    int TotalFrames,
    double TotalSeconds);

/// <summary>
/// Chooses the patches. All levels are spaced evenly in log light, because film responds to log
/// exposure. Patches are shuffled across frames, and shuffled again for each repeat, so screen or
/// lens non-uniformity can't line up with any one kind of patch, and a scratch or a heavy crop
/// can't remove the same patch from every copy.
/// </summary>
public static class ChartDesigner
{
    private const double AnchorLight = 0.18;
    private const int TargetSlots = 84;

    public static int MainPatchCount => 33 + 3 * 16 + (6 * 6 * 6 - 6);

    public static ChartPlan Plan(ChartDesignOptions o)
    {
        int w = o.HorizontalResolution, h = o.VerticalResolution;
        var (cols, rows) = ChooseGrid(w, h);
        int usable = cols * rows - 4;
        int main = (MainPatchCount + usable - 1) / usable;
        var factors = ReciprocityFactors(o);
        int repeats = Math.Clamp(o.Repeats, 1, 4);
        double seconds = (main * o.ReferenceSeconds + factors.Sum(f => f * o.ReferenceSeconds)) * repeats;
        return new ChartPlan(w, h, cols, rows, usable, main, factors.Length, (main + factors.Length) * repeats, seconds);
    }

    private static double[] ReciprocityFactors(ChartDesignOptions o) =>
        o.ReciprocityFactors.Where(f => f > 0 && Math.Abs(f - 1) > 1e-6).ToArray();

    /// <summary>A grid of about 84 slots whose patches come out as close to square as possible.</summary>
    public static (int Columns, int Rows) ChooseGrid(int width, int height)
    {
        var grid = ChartGeometry.GridV2(width, height);
        double gw = (grid.U1 - grid.U0) * width, gh = (grid.V1 - grid.V0) * height;
        (int, int) best = (12, 7);
        double bestScore = double.MaxValue;
        for (int rows = 2; rows <= 20; rows++)
        {
            for (int cols = 2; cols <= 30; cols++)
            {
                int n = rows * cols;
                if (n < 72 || n > 100) continue;
                double score = Math.Abs(Math.Log(gw / cols / (gh / rows))) + 0.002 * Math.Abs(n - TargetSlots);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = (cols, rows);
                }
            }
        }
        return best;
    }

    public static ChartSet Design(ChartDesignOptions o, GateRect gate)
    {
        if (o.Problem() is { } problem) throw new ArgumentException(problem);
        var plan = Plan(o);
        double gamma = o.DisplayGamma;
        ChartPatch Patch(string kind, double r, double g, double b) => new()
        {
            Kind = kind,
            Display = [Code(r, gamma), Code(g, gamma), Code(b, gamma)],
        };

        var neutral = new List<ChartPatch> { Patch("neutral", 0, 0, 0) };
        neutral.AddRange(LogLevels(32, -2.5).Select(l => Patch("neutral", l, l, l)));

        var wedges = new List<ChartPatch>();
        foreach (double l in LogLevels(16, -2.5))
        {
            wedges.Add(Patch("red", l, 0, 0));
            wedges.Add(Patch("green", 0, l, 0));
            wedges.Add(Patch("blue", 0, 0, l));
        }

        var levels = LogLevels(6, -2.3).ToList();
        var mixed = new List<ChartPatch>();
        foreach (double r in levels)
            foreach (double g in levels)
                foreach (double b in levels)
                    if (!(r == g && g == b)) mixed.Add(Patch("mixed", r, g, b));

        var pool = neutral.Concat(wedges).Concat(mixed).ToList();
        int slots = plan.Columns * plan.Rows;
        var anchorSlots = new[] { 0, plan.Columns - 1, slots - plan.Columns, slots - 1 };
        int usable = plan.PatchesPerFrame;

        var set = new ChartSet
        {
            Version = 2,
            Columns = plan.Columns,
            Rows = plan.Rows,
            ImageWidth = plan.Width,
            ImageHeight = plan.Height,
            Gate = gate,
            ReferenceSeconds = o.ReferenceSeconds,
            DisplayGamma = gamma,
            BackgroundCode = Code(AnchorLight, gamma),
        };

        var random = new Random(20261127);
        int number = 1;
        for (int repeat = 0; repeat < Math.Clamp(o.Repeats, 1, 4); repeat++)
        {
            var main = pool.OrderBy(_ => random.Next()).ToList();
            var designs = new List<(string Purpose, double Factor, List<ChartPatch> Patches)>();
            for (int i = 0; i < main.Count; i += usable)
            {
                var chunk = main.Skip(i).Take(usable).ToList();
                // Fill the last frame with extra neutrals rather than leaving holes.
                for (int j = 0; chunk.Count < usable; j++) chunk.Add(neutral[1 + j % (neutral.Count - 1)]);
                designs.Add(("main", 1, chunk));
            }
            foreach (double factor in ReciprocityFactors(o))
                designs.Add(("reciprocity", factor, neutral.Concat(neutral).OrderBy(_ => random.Next()).Take(usable).ToList()));

            foreach (var (purpose, factor, patches) in designs)
            {
                var frame = new ChartFrame
                {
                    Number = number++,
                    Seconds = Math.Round(o.ReferenceSeconds * factor, 4),
                    Purpose = purpose,
                };
                int next = 0;
                for (int s = 0; s < slots; s++)
                {
                    if (anchorSlots.Contains(s)) frame.Slots.Add(Patch("anchor", AnchorLight, AnchorLight, AnchorLight));
                    else frame.Slots.Add(next < patches.Count ? patches[next++] : null);
                }
                set.Frames.Add(frame);
            }
        }
        if (set.Frames.Count > 255) throw new InvalidOperationException("Too many chart frames; use fewer repeats or reciprocity times.");
        return set;
    }

    private static IEnumerable<double> LogLevels(int count, double lowLog10) =>
        Enumerable.Range(0, count).Select(i => Math.Pow(10, lowLog10 + (0 - lowLog10) * i / (count - 1)));

    private static double Code(double light, double gamma) => Math.Round(Math.Pow(Math.Clamp(light, 0, 1), 1 / gamma) * 65535) / 65535;
}

/// <summary>Where things are on a chart, in chart-normalised coordinates (0–1 across the chart).</summary>
public static class ChartGeometry
{
    /// <summary>Version 2 charts still read if up to this fraction of each dimension is lost from any edge.</summary>
    public const double CropTolerance = 0.08;
    public const int IdCells = 12;

    // Version 2 layout. Positions are fractions of each dimension; sizes are fractions of the shorter side.
    private const double MarkerCentre = 0.12;
    private const double MarkerSize = 0.025;
    private const double TopKeyOffset = 0.05;    // beside the top-left marker, toward top-right
    private const double BottomKeyOffset = 0.08; // beside the bottom-right marker, toward bottom-left
    private const double Clearance = 0.04;
    private const double IdCellWidth = 0.03, IdCellHeight = 0.012; // flat cells can't be mistaken for markers

    // Version 1 layout (kept so charts made earlier still read).
    private const double MarginV1 = 0.10;

    public readonly record struct Rect(double U0, double V0, double U1, double V1)
    {
        public Rect Shrink(double fraction)
        {
            double du = (U1 - U0) * fraction, dv = (V1 - V0) * fraction;
            return new Rect(U0 + du, V0 + dv, U1 - du, V1 - dv);
        }
    }

    public static (double W, double H) FrameSize(ChartSet set) =>
        set.Version >= 2 && set.ImageWidth > 0 ? (set.ImageWidth, set.ImageHeight) : (set.Gate.Width, set.Gate.Height);

    /// <summary>
    /// Marker centres. Version 2: top-left, top-right, bottom-right, bottom-left, top key, bottom key.
    /// Version 1: the flat-field target's five (four corners and a key).
    /// </summary>
    public static (double U, double V)[] Markers(ChartSet set)
    {
        if (set.Version < 2) return FlatFieldTarget.CentresNormalized(set.Gate);
        var (w, h) = FrameSize(set);
        double s = Math.Min(w, h), m = MarkerCentre;
        return [(m, m), (1 - m, m), (1 - m, 1 - m), (m, 1 - m), (m + TopKeyOffset * s / w, m), (1 - m - BottomKeyOffset * s / w, 1 - m)];
    }

    public static (double HalfU, double HalfV) MarkerHalfSize(ChartSet set)
    {
        if (set.Version < 2)
        {
            double half = FlatFieldTarget.HalfSizePx(set.Gate);
            return (half / set.Gate.Width, half / set.Gate.Height);
        }
        var (w, h) = FrameSize(set);
        double s = Math.Min(w, h);
        return (MarkerSize * s / 2 / w, MarkerSize * s / 2 / h);
    }

    internal static Rect GridV2(double w, double h)
    {
        double s = Math.Min(w, h);
        double u0 = MarkerCentre + (MarkerSize / 2 + Clearance) * s / w;
        double v0 = MarkerCentre + (MarkerSize / 2 + Clearance) * s / h;
        return new Rect(u0, v0, 1 - u0, 1 - v0);
    }

    public static Rect Grid(ChartSet set)
    {
        if (set.Version >= 2)
        {
            var (w, h) = FrameSize(set);
            return GridV2(w, h);
        }
        double margin = Math.Min(set.Gate.Width, set.Gate.Height) * MarginV1;
        double mu = margin / set.Gate.Width, mv = margin / set.Gate.Height;
        return new Rect(mu, mv, 1 - mu, 1 - mv);
    }

    public static Rect Patch(ChartSet set, int slot)
    {
        var grid = Grid(set);
        int col = slot % set.Columns, row = slot / set.Columns;
        double w = (grid.U1 - grid.U0) / set.Columns, h = (grid.V1 - grid.V0) / set.Rows;
        return new Rect(grid.U0 + col * w, grid.V0 + row * h, grid.U0 + (col + 1) * w, grid.V0 + (row + 1) * h).Shrink(0.10);
    }

    /// <summary>The central half of a patch, well clear of blur and flare at its edges.</summary>
    public static Rect Sample(ChartSet set, int slot) => Patch(set, slot).Shrink(0.25);

    /// <summary>The frame-number cells along the bottom, level with the bottom markers.</summary>
    public static Rect IdCell(ChartSet set, int index)
    {
        if (set.Version < 2)
        {
            var g = set.Gate;
            double m = Math.Min(g.Width, g.Height);
            double vc1 = 1 - FlatFieldTarget.Inset * m / g.Height;
            double half1 = FlatFieldTarget.Size * m / g.Height / 2;
            double w1 = 0.40 / IdCells;
            return new Rect(0.30 + index * w1, vc1 - half1, 0.30 + (index + 1) * w1, vc1 + half1).Shrink(0.08);
        }
        var (w, h) = FrameSize(set);
        double s = Math.Min(w, h);
        double cw = IdCellWidth * s / w, ch = IdCellHeight * s / h / 2, vc = 1 - MarkerCentre, u0 = 0.5 - IdCells / 2.0 * cw;
        return new Rect(u0 + index * cw, vc - ch, u0 + (index + 1) * cw, vc + ch).Shrink(0.08);
    }

    /// <summary>Start guard (1, 0), eight bits of the frame number, even parity, stop guard (1).</summary>
    public static bool[] IdBits(int number)
    {
        var bits = new bool[IdCells];
        bits[0] = true;
        bits[1] = false;
        int ones = 0;
        for (int i = 0; i < 8; i++)
        {
            bool bit = ((number >> (7 - i)) & 1) == 1;
            bits[2 + i] = bit;
            if (bit) ones++;
        }
        bits[10] = ones % 2 == 1;
        bits[11] = true;
        return bits;
    }
}

/// <summary>Draws chart frames as 16-bit RGB images.</summary>
public static class ChartRenderer
{
    public static (int Width, int Height) ImageSize(ChartSet set)
    {
        var (w, h) = ChartGeometry.FrameSize(set);
        return ((int)w, (int)h);
    }

    public static ushort[] Render(ChartSet set, ChartFrame frame)
    {
        var (width, height) = ImageSize(set);
        var pixels = new ushort[width * height * 3];
        Array.Fill(pixels, ToUShort(set.BackgroundCode));

        var (halfU, halfV) = ChartGeometry.MarkerHalfSize(set);
        foreach (var (u, v) in ChartGeometry.Markers(set))
            Fill(pixels, width, height, new ChartGeometry.Rect(u - halfU, v - halfV, u + halfU, v + halfV), 0, 0, 0);

        var bits = ChartGeometry.IdBits(frame.Number);
        for (int i = 0; i < bits.Length; i++)
            if (bits[i]) Fill(pixels, width, height, ChartGeometry.IdCell(set, i), 65535, 65535, 65535);

        for (int slot = 0; slot < frame.Slots.Count; slot++)
        {
            if (frame.Slots[slot] is not { } patch) continue;
            Fill(pixels, width, height, ChartGeometry.Patch(set, slot),
                ToUShort(patch.Display[0]), ToUShort(patch.Display[1]), ToUShort(patch.Display[2]));
        }
        return pixels;
    }

    private static ushort ToUShort(double code) => (ushort)Math.Round(Math.Clamp(code, 0, 1) * 65535);

    private static void Fill(ushort[] pixels, int width, int height, ChartGeometry.Rect r, ushort red, ushort green, ushort blue)
    {
        int x0 = Math.Max(0, (int)Math.Round(r.U0 * width)), x1 = Math.Min(width, (int)Math.Round(r.U1 * width));
        int y0 = Math.Max(0, (int)Math.Round(r.V0 * height)), y1 = Math.Min(height, (int)Math.Round(r.V1 * height));
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = (y * width + x) * 3;
                pixels[i] = red;
                pixels[i + 1] = green;
                pixels[i + 2] = blue;
            }
    }
}

public sealed record ChartReading(int? FrameNumber, bool FrameNumberTrusted, IReadOnlyList<PatchMeasurement> Patches,
    IReadOnlyList<string> Warnings, double GrainLevel);

/// <summary>Where a chart (or a verification frame, which uses the same markers) lies in a scan.</summary>
internal sealed record ChartLocation(double[] Homography, int Factor, int Margin, int? FrameNumber, bool Trusted, List<string> Warnings);

/// <summary>Finds a chart in a scan, cropped or not, and measures its patches.</summary>
public static class ChartReader
{
    private const int AnalysisWidth = 1500;
    private const int Candidates = 10;
    private const double MaxMarkerAreaRatio = 1.8;
    private const double MaxResidual = 0.25; // in marker sizes

    /// <param name="rgba64">The scan as 16-bit RGBA (as decoded), code values in the profile's scan encoding.</param>
    /// <param name="frameFromOrder">Frame number to assume if the code on the chart can't be read.</param>
    public static ChartReading Read(byte[] rgba64, int width, int height, ChartSet set, CaptureMedium medium,
        SourceEncoding scanEncoding, string sourceName, int? frameFromOrder)
    {
        var at = Locate(rgba64, width, height, set, medium, scanEncoding, sourceName, frameFromOrder);
        var warnings = at.Warnings;
        var frame = set.Frames.FirstOrDefault(f => f.Number == at.FrameNumber);
        if (frame is null)
            return new ChartReading(at.FrameNumber, at.Trusted, [], [.. warnings, $"{sourceName}: no frame {at.FrameNumber} in this chart set."], 0);

        ReadOnlySpan<ushort> pixels = MemoryMarshal.Cast<byte, ushort>(rgba64.AsSpan());
        var patches = new List<PatchMeasurement>();
        var grain = new List<double>();
        int skipped = 0, uneven = 0;
        for (int slot = 0; slot < frame.Slots.Count; slot++)
        {
            if (frame.Slots[slot] is not { } patch) continue;
            var area = AreaMeasure.Measure(pixels, width, height, at.Homography, at.Factor, at.Margin, ChartGeometry.Sample(set, slot), scanEncoding);
            if (area is not { } a)
            {
                skipped++;
                continue;
            }
            if (a.Uneven) uneven++;
            grain.Add(a.PixelSpread.Max());
            patches.Add(new PatchMeasurement(frame.Number, slot, patch.Kind, (double[])patch.Display.Clone(), frame.Seconds, a.Code, a.PixelSpread, sourceName));
        }
        if (skipped > 0) warnings.Add($"{sourceName}: {skipped} patch(es) fell outside the scan and were skipped.");
        if (uneven > 0)
            warnings.Add($"{sourceName}: {uneven} patch(es) are uneven beyond what grain explains (dust, a scratch or flare?). They're kept, but the fit may set them aside.");
        double grainLevel = grain.Count == 0 ? 0 : grain.Order().ElementAt(grain.Count / 2);
        return new ChartReading(frame.Number, at.Trusted, patches, warnings, grainLevel);
    }

    /// <summary>Finds the markers and reads the frame number.</summary>
    internal static ChartLocation Locate(byte[] rgba64, int width, int height, ChartSet set, CaptureMedium medium,
        SourceEncoding scanEncoding, string sourceName, int? frameFromOrder)
    {
        var warnings = new List<string>();
        var capture = CaptureImage.FromRgba64(rgba64, width, height, AnalysisWidth, ColorMath.ToCaptureEncoding(scanEncoding));
        int factor = Math.Max(1, width / AnalysisWidth); // the same factor FromRgba64 used
        double[] h = set.Version >= 2
            ? FindChart(capture, ChartGeometry.Markers(set), medium, sourceName)
            : FlatFieldBuilder.DetectHomography(capture, set.Gate, medium);

        ReadOnlySpan<ushort> pixels = MemoryMarshal.Cast<byte, ushort>(rgba64.AsSpan());
        // Keep samples a little way in from the scan's edges, where scanner masks blur and shade.
        int margin = Math.Max(3, (int)(0.005 * Math.Min(width, height)));

        var cellValues = new double[ChartGeometry.IdCells];
        bool idComplete = true;
        for (int i = 0; i < cellValues.Length; i++)
        {
            var cell = MeasureMedian(pixels, width, height, h, factor, margin, ChartGeometry.IdCell(set, i).Shrink(0.2), 5);
            if (cell is null) { idComplete = false; break; }
            cellValues[i] = (cell[0] + cell[1] + cell[2]) / 3;
        }

        int? number = null;
        bool trusted = false;
        double one = (cellValues[0] + cellValues[11]) / 2, zero = cellValues[1];
        if (idComplete && Math.Abs(one - zero) > 0.04)
        {
            var bits = cellValues.Select(v => Math.Abs(v - one) < Math.Abs(v - zero)).ToArray();
            int value = 0, ones = 0;
            for (int i = 0; i < 8; i++)
            {
                value = (value << 1) | (bits[2 + i] ? 1 : 0);
                if (bits[2 + i]) ones++;
            }
            bool parityOk = bits[10] == (ones % 2 == 1);
            bool guardsOk = bits[0] && !bits[1] && bits[11];
            if (parityOk && guardsOk && set.Frames.Any(f => f.Number == value))
            {
                number = value;
                trusted = true;
            }
        }
        if (number is null)
        {
            number = frameFromOrder;
            warnings.Add(frameFromOrder is null
                ? $"{sourceName}: the frame number couldn't be read."
                : $"{sourceName}: the frame number couldn't be read, so it's taken as frame {frameFromOrder} from the file order.");
        }
        return new ChartLocation(h, factor, margin, number, trusted, warnings);
    }

    /// <summary>
    /// Finds the six markers. Candidates are marker-like spots; every combination of six from the
    /// largest is tried, and the one kept is the set whose least-squares fit puts every marker where
    /// the chart layout says it should be. Extra spots (dust, part of a neighbouring frame) and the
    /// edges of a cropped scan therefore can't produce a wrong match.
    /// </summary>
    internal static double[] FindChart(CaptureImage capture, (double U, double V)[] markers, CaptureMedium medium, string sourceName)
    {
        var blobs = FlatFieldBuilder.FindMarkerBlobs(capture, medium).Take(Candidates).ToArray();
        double[]? best = null;
        double bestScore = MaxResidual;
        if (blobs.Length >= 6)
        {
            foreach (var combination in Combinations(blobs.Length, 6))
            {
                var six = combination.Select(i => blobs[i]).ToArray();
                int minArea = six.Min(b => b.Area), maxArea = six.Max(b => b.Area);
                if (maxArea > MaxMarkerAreaRatio * minArea) continue;

                var points = IdentifySix(six);
                double[] h;
                try { h = FlatFieldBuilder.SolveHomography(markers, points); }
                catch (InvalidOperationException) { continue; }

                double size = Math.Sqrt(six.Select(b => (double)b.Area).Order().ElementAt(3));
                double worst = 0;
                for (int i = 0; i < 6; i++)
                {
                    FlatFieldBuilder.Project(h, markers[i].U, markers[i].V, out double x, out double y);
                    worst = Math.Max(worst, Math.Sqrt((x - points[i].X) * (x - points[i].X) + (y - points[i].Y) * (y - points[i].Y)) / size);
                }
                if (worst < bestScore)
                {
                    bestScore = worst;
                    best = h;
                }
            }
        }
        return best ?? throw new InvalidOperationException(
            $"{sourceName}: couldn't find the chart's six markers (found {blobs.Length} marker-like spots). " +
            $"If the scan is cropped, it may be cropped too tightly: the markers sit {0.12:P0} in from each edge, so up to about {ChartGeometry.CropTolerance:P0} can be lost on any side. " +
            "On film, the background must also be exposed well above clear base.");
    }

    /// <summary>
    /// Orders six markers as top-left, top-right, bottom-right, bottom-left, top key, bottom key,
    /// whatever the scan's rotation or mirroring. The top key is the closest pair; the bottom key the
    /// next closest. In each pair the corner is the one farther from the middle.
    /// </summary>
    private static (double X, double Y)[] IdentifySix(FlatFieldBuilder.Blob[] six)
    {
        static double Dist(FlatFieldBuilder.Blob p, FlatFieldBuilder.Blob q) => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));

        var pairs = new List<(double D, int A, int B)>();
        for (int i = 0; i < 6; i++)
            for (int j = i + 1; j < 6; j++) pairs.Add((Dist(six[i], six[j]), i, j));
        pairs.Sort((x, y) => x.D.CompareTo(y.D));

        var (_, a, b) = pairs[0];
        var (_, c, d) = pairs.First(p => p.A != a && p.A != b && p.B != a && p.B != b);
        var centre = new FlatFieldBuilder.Blob(six.Average(p => p.X), six.Average(p => p.Y), 0);
        var (tl, topKey) = Dist(six[a], centre) > Dist(six[b], centre) ? (a, b) : (b, a);
        var (br, bottomKey) = Dist(six[c], centre) > Dist(six[d], centre) ? (c, d) : (d, c);

        var rest = Enumerable.Range(0, 6).Where(i => i != tl && i != topKey && i != br && i != bottomKey).ToArray();
        double kx = six[topKey].X - six[tl].X, ky = six[topKey].Y - six[tl].Y, kl = Math.Sqrt(kx * kx + ky * ky);
        double Along(int i)
        {
            double dx = six[i].X - six[tl].X, dy = six[i].Y - six[tl].Y;
            return (dx * kx + dy * ky) / (Math.Sqrt(dx * dx + dy * dy) * kl);
        }
        int tr = Along(rest[0]) > Along(rest[1]) ? rest[0] : rest[1];
        int bl = tr == rest[0] ? rest[1] : rest[0];

        return [.. new[] { tl, tr, br, bl, topKey, bottomKey }.Select(i => (six[i].X, six[i].Y))];
    }

    private static IEnumerable<int[]> Combinations(int n, int k)
    {
        var c = Enumerable.Range(0, k).ToArray();
        while (true)
        {
            yield return c;
            int i = k - 1;
            while (i >= 0 && c[i] == n - k + i) i--;
            if (i < 0) yield break;
            c[i]++;
            for (int j = i + 1; j < k; j++) c[j] = c[j - 1] + 1;
        }
    }

    /// <summary>Per-channel median of samples on an n × n grid (for the small frame-number cells), or null if off the scan.</summary>
    private static double[]? MeasureMedian(ReadOnlySpan<ushort> pixels, int width, int height, double[] h,
        int factor, int margin, ChartGeometry.Rect r, int n)
    {
        var samples = new List<double>[] { new(n * n), new(n * n), new(n * n) };
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                double u = r.U0 + (r.U1 - r.U0) * (i + 0.5) / n;
                double v = r.V0 + (r.V1 - r.V0) * (j + 0.5) / n;
                FlatFieldBuilder.Project(h, u, v, out double x, out double y);
                int px = (int)Math.Floor(x * factor), py = (int)Math.Floor(y * factor);
                if (px < margin || py < margin || px >= width - margin || py >= height - margin) return null;
                int index = (py * width + px) * 4;
                for (int c = 0; c < 3; c++) samples[c].Add(pixels[index + c] / 65535.0);
            }
        }
        return [.. samples.Select(list => list.Order().ElementAt(list.Count / 2))];
    }
}
