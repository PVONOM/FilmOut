using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FilmOut.Core;

public enum StockProcess
{
    /// <summary>More light makes denser film, as with print stock and camera negative.</summary>
    NegativeWorking,
    /// <summary>More light makes clearer film, as with reversal stock.</summary>
    PositiveWorking,
}

/// <summary>The parts of the station that a calibration depends on, recorded when charts are made.</summary>
public sealed class StationSnapshot
{
    public string? MonitorDevice { get; set; }
    public PanelType Panel { get; set; }
    public double DisplayGamma { get; set; } = 2.2;
    public int PanelBitDepth { get; set; } = 10;
    public int GateWidth { get; set; }
    public int GateHeight { get; set; }
    public bool FlatFieldOn { get; set; }
    public DateTime? FlatFieldBuilt { get; set; }
    public double RefreshHz { get; set; }

    public static StationSnapshot Capture(StationSettings station, GateRect gate, FlatFieldMap? activeFlatField, double refreshHz) => new()
    {
        MonitorDevice = station.OutputDeviceName,
        Panel = station.Panel,
        DisplayGamma = station.EotfGamma,
        PanelBitDepth = station.PanelBitDepth,
        GateWidth = gate.Width,
        GateHeight = gate.Height,
        FlatFieldOn = activeFlatField is not null,
        FlatFieldBuilt = activeFlatField?.Created,
        RefreshHz = refreshHz,
    };

    /// <summary>Plain-language differences that could make a calibration inaccurate.</summary>
    public IEnumerable<string> DifferencesFrom(StationSnapshot now)
    {
        if (!string.Equals(MonitorDevice, now.MonitorDevice, StringComparison.OrdinalIgnoreCase))
            yield return $"it was made on display {Short(MonitorDevice)}, and the output is now {Short(now.MonitorDevice)}";
        if (Panel != now.Panel) yield return $"the panel type was {PanelAdvice.Describe(Panel)}";
        if (Math.Abs(DisplayGamma - now.DisplayGamma) > 0.005)
            yield return string.Create(CultureInfo.InvariantCulture, $"the display gamma was {DisplayGamma:0.00}, now {now.DisplayGamma:0.00}");
        if (FlatFieldOn != now.FlatFieldOn)
            yield return FlatFieldOn ? "flat-field correction was on, and is now off" : "flat-field correction was off, and is now on";
        else if (FlatFieldOn && FlatFieldBuilt != now.FlatFieldBuilt)
            yield return "a different flat-field map is in use";
    }

    private static string Short(string? device) => device?.Replace(@"\\.\", "") ?? "(unknown)";
}

public sealed class CalibrationSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public bool IncludeInFit { get; set; } = true;
    public string? Notes { get; set; }
    /// <summary>Where the chart job was written (for convenience; not needed to use the session).</summary>
    public string? ChartFolder { get; set; }
    public ChartSet Charts { get; set; } = new();
    public StationSnapshot Station { get; set; } = new();

    /// <summary>Stored in the profile file as CSV, not JSON.</summary>
    [JsonIgnore]
    public List<PatchMeasurement> Measurements { get; set; } = [];

    [JsonIgnore]
    public int FramesRead => Measurements.Select(m => m.Frame).Distinct().Count();

    [JsonIgnore]
    public string Status
    {
        get
        {
            int read = FramesRead, total = Charts.Frames.Count;
            if (read == 0) return $"Waiting for scans of {total} frames";
            return read < total ? $"{read} of {total} frames read" : $"All {total} frames read";
        }
    }

    /// <summary>Replaces any earlier readings of the same frames.</summary>
    public void AddReadings(IEnumerable<PatchMeasurement> readings)
    {
        var list = readings.ToList();
        var frames = list.Select(m => m.Frame).ToHashSet();
        Measurements.RemoveAll(m => frames.Contains(m.Frame));
        Measurements.AddRange(list);
        Measurements.Sort((a, b) => a.Frame != b.Frame ? a.Frame.CompareTo(b.Frame) : a.Patch.CompareTo(b.Patch));
    }
}

/// <summary>
/// Everything known about one film stock: what it is, the calibration sessions (charts and their
/// measured scans), and the fitted model and conversion LUT. Stored as one portable file.
/// </summary>
public sealed class FilmStockProfile
{
    /// <summary>2 added verification sessions and refinements.</summary>
    public const int CurrentFormatVersion = 2;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New film stock";
    public string? Manufacturer { get; set; }
    public string? StockCode { get; set; }
    public StockProcess Process { get; set; } = StockProcess.NegativeWorking;
    /// <summary>The encoding of the scan files. Source images are compared with scans in this encoding.</summary>
    public SourceEncoding ScanEncoding { get; set; } = SourceEncoding.Srgb;
    public string? Lens { get; set; }
    public string? Lab { get; set; }
    public string? Scanner { get; set; }
    public string? Notes { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Modified { get; set; } = DateTime.Now;
    public List<CalibrationSession> Sessions { get; set; } = [];
    public FilmModel? Model { get; set; }
    public FitReport? Fit { get; set; }
    /// <summary>Which sessions the current fit used.</summary>
    public List<Guid> FittedSessions { get; set; } = [];
    /// <summary>Checks against example images.</summary>
    public List<VerificationSession> Verifications { get; set; } = [];
    /// <summary>Set when the conversion has been refined from verification results.</summary>
    public RefinementInfo? Refinement { get; set; }

    /// <summary>The conversion in use (refined, if a refinement has been applied).</summary>
    [JsonIgnore] public float[]? Lut { get; set; }
    /// <summary>The conversion straight from the fit, kept while a refinement is applied so it can be removed.</summary>
    [JsonIgnore] public float[]? BaseLut { get; set; }
    [JsonIgnore] public string LutFingerprint => Lut is null ? "" : Verification.Fingerprint(Lut);
    [JsonIgnore] public int LutSize { get; set; }
    [JsonIgnore] public bool IsFitted => Model is not null && Lut is not null && LutSize >= 2;

    [JsonIgnore]
    public string Summary
    {
        get
        {
            string kind = Process == StockProcess.NegativeWorking ? "negative-working" : "positive-working";
            if (!IsFitted) return Sessions.Count == 0 ? $"{kind}, not calibrated" : $"{kind}, not fitted yet";
            string refined = Refinement is { } r ? $", refined ({r.Rounds} round{(r.Rounds == 1 ? "" : "s")})" : "";
            return string.Create(CultureInfo.InvariantCulture, $"{kind}, fitted {Fit?.Fitted:d MMM yyyy}, mean ΔE {Fit?.MeanDeltaE:0.00}{refined}");
        }
    }

    public CaptureMedium ScanMedium =>
        Process == StockProcess.NegativeWorking ? CaptureMedium.NegativeWorkingFilm : CaptureMedium.DigitalCamera;

    public StockLut? ToStockLut() =>
        IsFitted ? new StockLut(Id, Name, LutSize, Lut!, Model!.ScanEncoding) : null;
}

/// <summary>
/// The .fostock file: a zip with a manifest, the profile as JSON, each session's measurements as
/// CSV, and the conversion as a standard .cube 3D LUT. Unknown entries and JSON fields are ignored
/// when reading, so files from later versions of the same format still open.
/// </summary>
public static class FilmStockFile
{
    public const string Extension = ".fostock";
    private const string FormatName = "FilmOut film stock";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record Manifest(string Format, int FormatVersion, string AppVersion, Guid Id, string Name, DateTime Saved);

    public static void Save(FilmStockProfile profile, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        using (var stream = File.Create(temp))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            string appVersion = typeof(FilmStockFile).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            Write(zip, "manifest.json", JsonSerializer.Serialize(
                new Manifest(FormatName, FilmStockProfile.CurrentFormatVersion, appVersion, profile.Id, profile.Name, DateTime.Now), Json));
            Write(zip, "stock.json", JsonSerializer.Serialize(profile, Json));
            foreach (var session in profile.Sessions)
                Write(zip, $"sessions/{session.Id:N}.csv", MeasurementsToCsv(session.Measurements));
            foreach (var check in profile.Verifications)
                Write(zip, $"verifications/{check.Id:N}.csv", SamplesToCsv(check.Samples));
            if (profile.IsFitted)
                Write(zip, "inverse.cube", CubeLut.Write(profile.Lut!, profile.LutSize,
                    $"FilmOut {profile.Name}: target (scan encoding) to display code values"));
            if (profile.IsFitted && profile.BaseLut is not null)
                Write(zip, "inverse-base.cube", CubeLut.Write(profile.BaseLut, profile.LutSize,
                    $"FilmOut {profile.Name}: the fitted conversion before refinement"));
            Write(zip, "README.txt",
                "FilmOut film stock profile.\r\n\r\n" +
                "stock.json      what the stock is, the calibration sessions and charts, and the fitted model\r\n" +
                "sessions/*.csv  the measured chart patches, one file per session\r\n" +
                "verifications/*.csv  areas of example images: wanted and measured scan colours\r\n" +
                "inverse.cube    the conversion as a 3D LUT: wanted scan values in, display values out\r\n" +
                "inverse-base.cube  the fitted conversion before refinement (present only when refined)\r\n");
        }
        File.Move(temp, path, overwrite: true);
    }

    public static FilmStockProfile Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var manifestEntry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("This isn't a FilmOut film stock file.");
        var manifest = JsonSerializer.Deserialize<Manifest>(Read(manifestEntry), Json);
        if (manifest is null || manifest.Format != FormatName) throw new InvalidDataException("This isn't a FilmOut film stock file.");
        if (manifest.FormatVersion > FilmStockProfile.CurrentFormatVersion)
            throw new InvalidDataException($"“{manifest.Name}” was saved by a newer version of FilmOut. Update FilmOut to open it.");

        var profile = JsonSerializer.Deserialize<FilmStockProfile>(Read(zip.GetEntry("stock.json")
            ?? throw new InvalidDataException("The film stock file is incomplete.")), Json)
            ?? throw new InvalidDataException("The film stock file is empty.");

        profile.Sessions ??= [];
        profile.FittedSessions ??= [];
        foreach (var session in profile.Sessions)
        {
            session.Charts ??= new ChartSet();
            session.Station ??= new StationSnapshot();
            var entry = zip.GetEntry($"sessions/{session.Id:N}.csv");
            session.Measurements = entry is null ? [] : MeasurementsFromCsv(Read(entry));
        }

        profile.Verifications ??= [];
        foreach (var check in profile.Verifications)
        {
            check.Layout ??= new ChartSet();
            check.Images ??= [];
            check.Station ??= new StationSnapshot();
            var entry = zip.GetEntry($"verifications/{check.Id:N}.csv");
            check.Samples = entry is null ? [] : SamplesFromCsv(Read(entry));
        }

        profile.Model?.Invalidate();
        if (zip.GetEntry("inverse.cube") is { } cube && profile.Model is not null)
        {
            var (lut, size) = CubeLut.Read(Read(cube));
            profile.Lut = lut;
            profile.LutSize = size;
            if (zip.GetEntry("inverse-base.cube") is { } baseCube)
            {
                var (baseLut, baseSize) = CubeLut.Read(Read(baseCube));
                if (baseSize == size) profile.BaseLut = baseLut;
            }
        }
        profile.FormatVersion = FilmStockProfile.CurrentFormatVersion;
        return profile;
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static string Read(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string MeasurementsToCsv(IEnumerable<PatchMeasurement> measurements)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("frame,patch,kind,display_r,display_g,display_b,seconds,scan_r,scan_g,scan_b,spread_r,spread_g,spread_b,source\n");
        foreach (var m in measurements)
        {
            sb.Append(ci, $"{m.Frame},{m.Patch},{m.Kind},{m.Display[0]:R},{m.Display[1]:R},{m.Display[2]:R},{m.Seconds:R},");
            sb.Append(ci, $"{m.Scan[0]:R},{m.Scan[1]:R},{m.Scan[2]:R},{m.Spread[0]:R},{m.Spread[1]:R},{m.Spread[2]:R},");
            sb.Append('"').Append(m.Source.Replace("\"", "\"\"")).Append("\"\n");
        }
        return sb.ToString();
    }

    private static string SamplesToCsv(IEnumerable<VerificationSample> samples)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("frame,area,target_r,target_g,target_b,measured_r,measured_g,measured_b\n");
        foreach (var x in samples)
            sb.Append(ci, $"{x.Frame},{x.Tile},{x.Target[0]:R},{x.Target[1]:R},{x.Target[2]:R},{x.Measured[0]:R},{x.Measured[1]:R},{x.Measured[2]:R}\n");
        return sb.ToString();
    }

    private static List<VerificationSample> SamplesFromCsv(string csv)
    {
        var ci = CultureInfo.InvariantCulture;
        var result = new List<VerificationSample>();
        foreach (var line in csv.Split('\n').Skip(1))
        {
            var f = line.Trim().Split(',');
            if (f.Length < 8) continue;
            double D(int i) => double.Parse(f[i], ci);
            result.Add(new VerificationSample(int.Parse(f[0], ci), int.Parse(f[1], ci), [D(2), D(3), D(4)], [D(5), D(6), D(7)]));
        }
        return result;
    }

    private static List<PatchMeasurement> MeasurementsFromCsv(string csv)
    {
        var ci = CultureInfo.InvariantCulture;
        var result = new List<PatchMeasurement>();
        foreach (var line in csv.Split('\n').Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int quote = line.IndexOf(",\"", StringComparison.Ordinal);
            string source = quote >= 0 ? line[(quote + 2)..].TrimEnd('\r').TrimEnd('"').Replace("\"\"", "\"") : "";
            var f = (quote >= 0 ? line[..quote] : line).Split(',');
            if (f.Length < 13) continue;
            double D(int i) => double.Parse(f[i], ci);
            result.Add(new PatchMeasurement(int.Parse(f[0], ci), int.Parse(f[1], ci), f[2],
                [D(3), D(4), D(5)], D(6), [D(7), D(8), D(9)], [D(10), D(11), D(12)], source));
        }
        return result;
    }
}

/// <summary>Reads and writes 3D LUTs in the .cube format used by Resolve and most grading tools.</summary>
public static class CubeLut
{
    public static string Write(float[] rgb, int size, string title)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("TITLE \"").Append(title.Replace('"', '\'')).Append("\"\n");
        sb.Append(ci, $"LUT_3D_SIZE {size}\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n");
        for (int i = 0; i < size * size * size; i++)
            sb.Append(ci, $"{rgb[i * 3]:0.000000} {rgb[i * 3 + 1]:0.000000} {rgb[i * 3 + 2]:0.000000}\n");
        return sb.ToString();
    }

    public static (float[] Rgb, int Size) Read(string text)
    {
        var ci = CultureInfo.InvariantCulture;
        int size = 0;
        var values = new List<float>();
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.Ordinal))
            {
                size = int.Parse(line[11..].Trim(), ci);
                continue;
            }
            if (char.IsLetter(line[0])) continue; // TITLE, DOMAIN_MIN, DOMAIN_MAX
            foreach (var part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                values.Add(float.Parse(part, ci));
        }
        if (size < 2 || values.Count != size * size * size * 3)
            throw new InvalidDataException("The LUT in the film stock file is damaged.");
        return (values.ToArray(), size);
    }
}

public enum ImportOutcome { Added, Replaced, AddedAsCopy }

/// <summary>
/// The installed film stocks: every .fostock file in one folder. Profiles are identified by the ID
/// inside the file, not by file name, so files can be renamed, backed up and moved freely.
/// </summary>
public sealed class FilmStockLibrary
{
    private readonly Dictionary<Guid, (string Path, FilmStockProfile Profile)> _items = new();

    public FilmStockLibrary(string? folder = null)
    {
        Folder = folder ?? DefaultFolder;
        Refresh();
    }

    public static string DefaultFolder => Path.Combine(StationSettings.Folder, "Film stocks");

    public string Folder { get; }

    public IReadOnlyList<FilmStockProfile> Profiles =>
        _items.Values.Select(v => v.Profile).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public List<string> LoadErrors { get; } = [];

    public void Refresh()
    {
        Directory.CreateDirectory(Folder);
        _items.Clear();
        LoadErrors.Clear();
        foreach (string path in Directory.EnumerateFiles(Folder, "*" + FilmStockFile.Extension))
        {
            try
            {
                var profile = FilmStockFile.Load(path);
                if (_items.TryGetValue(profile.Id, out var existing))
                {
                    LoadErrors.Add($"{Path.GetFileName(path)} has the same ID as {Path.GetFileName(existing.Path)}; only the newer one is used.");
                    if (profile.Modified <= existing.Profile.Modified) continue;
                }
                _items[profile.Id] = (path, profile);
            }
            catch (Exception ex)
            {
                LoadErrors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }
    }

    public FilmStockProfile? Find(Guid id) => _items.TryGetValue(id, out var item) ? item.Profile : null;

    public string? PathOf(Guid id) => _items.TryGetValue(id, out var item) ? item.Path : null;

    public FilmStockProfile Create(string name)
    {
        var profile = new FilmStockProfile { Name = name };
        Save(profile);
        return profile;
    }

    public void Save(FilmStockProfile profile)
    {
        profile.Modified = DateTime.Now;
        string path = PathOf(profile.Id) ?? Path.Combine(Folder, FileNameFor(profile));
        FilmStockFile.Save(profile, path);
        _items[profile.Id] = (path, profile);
    }

    public FilmStockProfile Duplicate(FilmStockProfile profile, string? name = null)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"filmout-{Guid.NewGuid():N}{FilmStockFile.Extension}");
        FilmStockFile.Save(profile, temp);
        var copy = FilmStockFile.Load(temp);
        File.Delete(temp);
        copy.Id = Guid.NewGuid();
        copy.Name = name ?? profile.Name + " copy";
        copy.Created = DateTime.Now;
        Save(copy);
        return copy;
    }

    /// <summary>Removed profiles are moved to a "Removed" subfolder rather than deleted.</summary>
    public void Remove(Guid id)
    {
        if (!_items.TryGetValue(id, out var item)) return;
        string removed = Path.Combine(Folder, "Removed");
        Directory.CreateDirectory(removed);
        File.Move(item.Path, Path.Combine(removed, $"{Path.GetFileNameWithoutExtension(item.Path)}-{DateTime.Now:yyyyMMddHHmmss}{FilmStockFile.Extension}"));
        _items.Remove(id);
    }

    /// <summary>Peeks at a file before importing it, to see whether the same stock is already installed.</summary>
    public static FilmStockProfile Inspect(string path) => FilmStockFile.Load(path);

    public (FilmStockProfile Profile, ImportOutcome Outcome) Import(string path, bool replaceIfPresent)
    {
        var profile = FilmStockFile.Load(path);
        if (_items.ContainsKey(profile.Id))
        {
            if (replaceIfPresent)
            {
                FilmStockFile.Save(profile, PathOf(profile.Id)!);
                _items[profile.Id] = (PathOf(profile.Id)!, profile);
                return (profile, ImportOutcome.Replaced);
            }
            profile.Id = Guid.NewGuid();
            profile.Name += " (imported)";
            Save(profile);
            return (profile, ImportOutcome.AddedAsCopy);
        }
        string target = Path.Combine(Folder, FileNameFor(profile));
        FilmStockFile.Save(profile, target);
        _items[profile.Id] = (target, profile);
        return (profile, ImportOutcome.Added);
    }

    public void Export(FilmStockProfile profile, string path) => FilmStockFile.Save(profile, path);

    private static string FileNameFor(FilmStockProfile profile)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string name = new string(profile.Name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (name.Length == 0) name = "Film stock";
        if (name.Length > 60) name = name[..60];
        return $"{name} {profile.Id.ToString("N")[..8]}{FilmStockFile.Extension}";
    }
}
