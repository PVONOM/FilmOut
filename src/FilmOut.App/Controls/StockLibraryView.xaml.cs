using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FilmOut.Core;
using FilmOut.Rendering;
using Microsoft.Win32;

namespace FilmOut.App.Controls;

/// <summary>
/// The film stock library: one portable profile per stock, its calibration sessions, reading
/// scanned charts, and fitting.
/// </summary>
public partial class StockLibraryView : UserControl
{
    private bool _suppress = true;
    private bool _busy;
    private CancellationTokenSource? _cancel;

    public StockLibraryView()
    {
        InitializeComponent();
        Library = new FilmStockLibrary();

        ProcessCombo.Items.Add(new ComboBoxItem { Content = "Negative-working (print stock, camera negative)", Tag = StockProcess.NegativeWorking });
        ProcessCombo.Items.Add(new ComboBoxItem { Content = "Positive-working (reversal)", Tag = StockProcess.PositiveWorking });
        foreach (var (encoding, label) in new[]
                 {
                     (SourceEncoding.Srgb, "sRGB (most scanner software)"),
                     (SourceEncoding.Gamma22, "Gamma 2.2"),
                     (SourceEncoding.Gamma24, "Gamma 2.4"),
                     (SourceEncoding.Linear, "Linear (raw scans)"),
                 })
            ScanEncodingCombo.Items.Add(new ComboBoxItem { Content = label, Tag = encoding });

        Loaded += (_, _) =>
        {
            RefreshList();
            _suppress = false;
        };
    }

    public FilmStockLibrary Library { get; }

    /// <summary>The gate and station as they are now, or null if the output hasn't been started.</summary>
    public Func<(GateRect Gate, StationSnapshot Station)?>? CurrentStation { get; set; }

    /// <summary>A profile was added, removed, renamed or refitted.</summary>
    public event Action? LibraryChanged;

    public event Action<string>? OpenJobRequested;

    public event Action<string>? StatusChanged;

    private FilmStockProfile? Selected => StockList.SelectedItem as FilmStockProfile;

    private CalibrationSession? SelectedSession =>
        SessionList.SelectedItem as CalibrationSession ?? Selected?.Sessions.LastOrDefault();

    public void Select(Guid id)
    {
        var match = Library.Profiles.FirstOrDefault(p => p.Id == id);
        if (match is not null) StockList.SelectedItem = match;
    }

    private void RefreshList(Guid? select = null)
    {
        Guid? keep = select ?? Selected?.Id;
        StockList.ItemsSource = Library.Profiles;
        if (keep is { } id) Select(id);
        if (StockList.SelectedItem is null && StockList.Items.Count > 0) StockList.SelectedIndex = 0;
        LibraryInfoText.Text = $"Stored in {Library.Folder}" +
            (Library.LoadErrors.Count > 0 ? "\n\nNot loaded:\n" + string.Join("\n", Library.LoadErrors) : "");
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        var p = Selected;
        bool has = p is not null;
        DetailsPanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        ExportButton.IsEnabled = DuplicateButton.IsEnabled = RemoveButton.IsEnabled = has && !_busy;
        if (p is null) return;

        bool previous = _suppress;
        _suppress = true;
        NameBox.Text = p.Name;
        ManufacturerBox.Text = p.Manufacturer ?? "";
        CodeBox.Text = p.StockCode ?? "";
        LensBox.Text = p.Lens ?? "";
        LabBox.Text = p.Lab ?? "";
        ScannerBox.Text = p.Scanner ?? "";
        NotesBox.Text = p.Notes ?? "";
        ProcessCombo.SelectedItem = ProcessCombo.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, p.Process));
        ScanEncodingCombo.SelectedItem = ScanEncodingCombo.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, p.ScanEncoding));
        SessionList.ItemsSource = null;
        SessionList.ItemsSource = p.Sessions;
        _suppress = previous;

        FitReportText.Text = p.Fit is { } fit
            ? $"Fitted {fit.Fitted:d MMM yyyy, HH:mm} from {p.FittedSessions.Count} session(s).\n\n{fit.Summary}"
            : "Not fitted yet. Read the scans of at least one complete session, then fit.";
        ExportLutButton.IsEnabled = p.IsFitted && !_busy;
        MakeChartsButton.IsEnabled = ReadScansButton.IsEnabled = FitButton.IsEnabled = !_busy;
        RemoveSessionButton.IsEnabled = !_busy && p.Sessions.Count > 0;
        UpdateSessionInfo();

        VerificationList.ItemsSource = null;
        VerificationList.ItemsSource = p.Verifications;
        MakeVerificationButton.IsEnabled = ReadVerificationButton.IsEnabled = !_busy && p.IsFitted;
        ApplyRefinementButton.IsEnabled = !_busy && UsableVerifications(p).Count > 0;
        RemoveRefinementButton.IsEnabled = !_busy && p.BaseLut is not null;
        UpdateVerificationInfo();
    }

    private void UpdateSessionInfo()
    {
        var s = SelectedSession;
        if (s is null)
        {
            SessionInfoText.Text = "No sessions yet. Start with Make chart job.";
            return;
        }
        var ci = CultureInfo.InvariantCulture;
        int main = s.Charts.Frames.Count(f => f.Purpose == "main"), recip = s.Charts.Frames.Count - main;
        // A conditional can't sit inside an interpolated-string handler, so the layout text is built first.
        string layout = s.Charts.Version >= 2
            ? string.Create(ci, $"{s.Charts.ImageWidth} × {s.Charts.ImageHeight} ({s.Charts.AspectText})")
            : string.Create(ci, $"laid out on the {s.Charts.Gate.Width} × {s.Charts.Gate.Height} gate (an early layout: its scans must not be cropped)");
        SessionInfoText.Text = string.Create(ci,
            $"{s.Name}: {s.Charts.Frames.Count} frames ({main} main, {recip} reciprocity), {layout}, reference time {s.Charts.ReferenceSeconds:0.###} s, " +
            $"display gamma {s.Station.DisplayGamma:0.00}, flat field {(s.Station.FlatFieldOn ? "on" : "off")}. {s.Status}, {s.Measurements.Count} patches measured.") +
            (s.ChartFolder is { } folder ? $"\nCharts: {folder}" : "");
    }

    private void Save(FilmStockProfile profile, bool listChanged = false)
    {
        try
        {
            Library.Save(profile);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Couldn't save the film stock", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (listChanged)
        {
            RefreshList(profile.Id);
            LibraryChanged?.Invoke();
        }
    }

    private void SetBusy(bool busy, string text = "")
    {
        _busy = busy;
        WorkProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        WorkText.Text = text;
        CancelButton.IsEnabled = busy && _cancel is not null;
        StockList.IsEnabled = !busy;
        RefreshDetails();
    }

    private void Status(string text) => StatusChanged?.Invoke(text);

    // ---- Library ------------------------------------------------------------------------------

    private void StockList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshDetails();

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var profile = Library.Create("New film stock");
        RefreshList(profile.Id);
        LibraryChanged?.Invoke();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import film stocks",
            Filter = $"FilmOut film stocks (*{FilmStockFile.Extension})|*{FilmStockFile.Extension}",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        Guid? last = null;
        var results = new List<string>();
        foreach (string path in dialog.FileNames)
        {
            try
            {
                var incoming = FilmStockLibrary.Inspect(path);
                bool replace = false;
                if (Library.Find(incoming.Id) is { } installed)
                {
                    var answer = MessageBox.Show(Window.GetWindow(this),
                        $"“{installed.Name}” is already installed (last saved {installed.Modified:d MMM yyyy HH:mm}). " +
                        $"The file you're importing was last saved {incoming.Modified:d MMM yyyy HH:mm}.\n\n" +
                        "Yes: replace the installed copy. Jobs that use it will use the imported one.\n" +
                        "No: keep both. The imported copy gets a new identity, so existing jobs are unaffected.\n" +
                        "Cancel: skip this file.",
                        "Film stock already installed", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                    if (answer == MessageBoxResult.Cancel) continue;
                    replace = answer == MessageBoxResult.Yes;
                }
                var (profile, outcome) = Library.Import(path, replace);
                last = profile.Id;
                results.Add(outcome switch
                {
                    ImportOutcome.Replaced => $"Replaced {profile.Name}.",
                    ImportOutcome.AddedAsCopy => $"Added {profile.Name} as a separate copy.",
                    _ => $"Added {profile.Name}.",
                });
            }
            catch (Exception ex)
            {
                results.Add($"{System.IO.Path.GetFileName(path)}: {ex.Message}");
            }
        }
        RefreshList(last);
        LibraryChanged?.Invoke();
        Status(string.Join(" ", results));
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        var dialog = new SaveFileDialog
        {
            Title = "Export film stock",
            FileName = profile.Name + FilmStockFile.Extension,
            Filter = $"FilmOut film stock (*{FilmStockFile.Extension})|*{FilmStockFile.Extension}",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            Library.Export(profile, dialog.FileName);
            Status($"Exported {profile.Name} to {dialog.FileName}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Couldn't export the film stock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        var copy = Library.Duplicate(profile);
        RefreshList(copy.Id);
        LibraryChanged?.Invoke();
        Status($"Made {copy.Name}. It has its own identity, so jobs using the original are unaffected.");
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        if (MessageBox.Show(Window.GetWindow(this),
                $"Remove {profile.Name}? Jobs that use it will show black until another stock is chosen. " +
                "The file is moved to the library's Removed folder, so it can be recovered.",
                "Remove film stock", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        Library.Remove(profile.Id);
        RefreshList();
        LibraryChanged?.Invoke();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Library.Folder}\"") { UseShellExecute = true });

    // ---- Stock details ------------------------------------------------------------------------

    private void Field_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppress || Selected is not { } p) return;
        var box = (TextBox)sender;
        string? value = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
        bool nameChanged = false;
        switch ((string)box.Tag)
        {
            case "name":
                if (value is null || value == p.Name) return;
                p.Name = value;
                nameChanged = true;
                break;
            case "manufacturer": if (value == p.Manufacturer) return; p.Manufacturer = value; break;
            case "code": if (value == p.StockCode) return; p.StockCode = value; break;
            case "lens": if (value == p.Lens) return; p.Lens = value; break;
            case "lab": if (value == p.Lab) return; p.Lab = value; break;
            case "scanner": if (value == p.Scanner) return; p.Scanner = value; break;
            case "notes": if (value == p.Notes) return; p.Notes = value; break;
        }
        Save(p, listChanged: nameChanged);
    }

    private void ProcessCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Selected is not { } p || ProcessCombo.SelectedItem is not ComboBoxItem { Tag: StockProcess process }) return;
        p.Process = process;
        Save(p, listChanged: true);
    }

    private void ScanEncodingCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || Selected is not { } p || ScanEncodingCombo.SelectedItem is not ComboBoxItem { Tag: SourceEncoding encoding }) return;
        p.ScanEncoding = encoding;
        Save(p);
        if (p.IsFitted)
            Status("The current fit was made with the old scan encoding and stays in use until you fit again.");
    }

    // ---- Sessions -----------------------------------------------------------------------------

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSessionInfo();

    private void IncludeInFit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } p) Save(p);
    }

    private void RemoveSession_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p || SelectedSession is not { } s) return;
        if (MessageBox.Show(Window.GetWindow(this),
                $"Remove the session “{s.Name}” and its {s.Measurements.Count} measurements from {p.Name}? The current fit is kept until you fit again.",
                "Remove session", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        p.Sessions.Remove(s);
        Save(p);
        RefreshDetails();
    }

    private async void MakeCharts_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        var current = CurrentStation?.Invoke();
        if (current is null)
        {
            Status("Start the output first, so the charts match the screen and the camera gate.");
            return;
        }
        var (gate, station) = current.Value;

        var dialog = new ChartOptionsWindow(profile, station.DisplayGamma, gate) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var options = dialog.Options;
        string folder = dialog.Folder;

        SetBusy(true, "Making the charts…");
        try
        {
            var set = await Task.Run(() =>
            {
                var design = ChartDesigner.Design(options, gate);
                Directory.CreateDirectory(folder);
                var (w, h) = ChartRenderer.ImageSize(design);
                foreach (var frame in design.Frames)
                    ImageEncoder.SavePng48(System.IO.Path.Combine(folder, $"chart_{frame.Number:000}.png"), w, h,
                        ChartRenderer.Render(design, frame));
                return design;
            });

            var session = new CalibrationSession
            {
                Name = dialog.SessionName,
                Charts = set,
                Station = station,
                ChartFolder = folder,
            };
            profile.Sessions.Add(session);
            Save(profile);

            // The charts become an ordinary job, shot in run mode like anything else.
            var job = Job.Open(folder);
            job.Settings.Mode = ImageMode.CalibrationChart;
            job.Settings.Fit = FitMode.Fit;
            job.Settings.Scale = 1;
            job.Settings.OffsetX = job.Settings.OffsetY = 0;
            job.Settings.DefaultTimeSeconds = options.ReferenceSeconds;
            job.Settings.FilmStockId = profile.Id;
            job.Settings.FilmStockName = profile.Name;
            job.Settings.CalibrationSessionId = session.Id;
            foreach (var image in job.Images)
            {
                var frame = set.Frames.FirstOrDefault(f => f.Number == image.SequenceNumber);
                if (frame is not null) image.Settings.TimeSeconds = frame.Seconds;
            }
            job.Save();

            SetBusy(false);
            double total = set.Frames.Sum(f => f.Seconds);
            if (MessageBox.Show(Window.GetWindow(this),
                    $"Made {set.Frames.Count} chart frames in\n{folder}\n\nTotal exposure {ExposureMath.FormatDuration(total)}. " +
                    $"The charts are {set.ImageWidth} × {set.ImageHeight} pixels ({set.AspectText}). " +
                    "Shoot them in run mode, in order, on one roll. Then have the roll processed normally and scan every frame with the same fixed scanner settings. " +
                    $"Scans can be cropped by up to {ChartGeometry.CropTolerance:P0} on any side.\n\n" +
                    "Open the chart job now?", "Charts made", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                OpenJobRequested?.Invoke(folder);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Couldn't make the charts", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ReadScans_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        if (SelectedSession is not { } session)
        {
            Status("Make a chart job first; scans are read against its charts.");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = $"Choose the scans of “{session.Name}”",
            Filter = "Scans (*.tif, *.tiff, *.png)|*.tif;*.tiff;*.png|All files|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var files = dialog.FileNames.OrderBy(f => f, NaturalSortComparer.Instance).ToList();
        bool orderIsFrames = files.Count == session.Charts.Frames.Count;

        _cancel = new CancellationTokenSource();
        SetBusy(true, "Reading scans…");
        var progress = new Progress<string>(t => WorkText.Text = t);
        try
        {
            var token = _cancel.Token;
            var (readings, report) = await Task.Run(() =>
            {
                var all = new List<PatchMeasurement>();
                var lines = new List<string>();
                for (int i = 0; i < files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string name = System.IO.Path.GetFileName(files[i]);
                    ((IProgress<string>)progress).Report($"Reading {name} ({i + 1} of {files.Count})…");
                    try
                    {
                        var image = ImageDecoder.Decode(files[i]);
                        var reading = ChartReader.Read(image.Rgba64, image.Width, image.Height, session.Charts,
                            profile.ScanMedium, profile.ScanEncoding, name,
                            orderIsFrames ? session.Charts.Frames[i].Number : null);
                        all.AddRange(reading.Patches);
                        lines.Add(reading.Patches.Count > 0
                            ? $"{name}: frame {reading.FrameNumber}, {reading.Patches.Count} patches, each averaged over its area (pixel-to-pixel grain about ±{reading.GrainLevel:0.000})."
                            : $"{name}: nothing read.");
                        lines.AddRange(reading.Warnings.Take(5));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        lines.Add($"{name}: {ex.Message}");
                    }
                }
                return (all, lines);
            }, token);

            session.AddReadings(readings);
            Save(profile);
            SetBusy(false);
            RefreshDetails();
            ShowReport("Scans read", $"{session.Status}.", report);
        }
        catch (OperationCanceledException)
        {
            SetBusy(false, "Cancelled.");
        }
        finally
        {
            _cancel = null;
            CancelButton.IsEnabled = false;
        }
    }

    // ---- Fitting ------------------------------------------------------------------------------

    private async void Fit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile) return;
        var sessions = profile.Sessions.Where(s => s.IncludeInFit && s.Measurements.Count > 0).ToList();
        if (sessions.Count == 0)
        {
            Status("Read the scans of at least one session, and tick it in the Use column.");
            return;
        }

        double gamma = sessions[0].Station.DisplayGamma;
        if (sessions.Any(s => Math.Abs(s.Station.DisplayGamma - gamma) > 0.005))
            Status("The sessions were made with different display gamma settings; the first session's is used.");
        double reference = sessions.GroupBy(s => s.Charts.ReferenceSeconds).OrderByDescending(g => g.Count()).First().Key;
        var data = sessions.SelectMany(s => s.Measurements).ToList();
        var options = new FitOptions(gamma, reference, profile.ScanEncoding);

        _cancel = new CancellationTokenSource();
        SetBusy(true, "Fitting the film model…");
        var progress = new Progress<string>(t => WorkText.Text = t);
        try
        {
            var token = _cancel.Token;
            var result = await Task.Run(() => FilmModelFitter.Fit(data, options, progress, token), token);
            profile.Model = result.Model;
            profile.Fit = result.Report;
            profile.Lut = result.Lut;
            profile.LutSize = result.LutSize;
            profile.FittedSessions = sessions.Select(s => s.Id).ToList();
            profile.BaseLut = null;   // a new fit replaces any refinement
            profile.Refinement = null;
            Save(profile, listChanged: true);
            SetBusy(false, "Fitted.");
            Status($"Fitted {profile.Name}: mean ΔE {result.Report.MeanDeltaE:0.00} against the scans.");
        }
        catch (OperationCanceledException)
        {
            SetBusy(false, "Cancelled.");
        }
        catch (Exception ex)
        {
            SetBusy(false);
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Couldn't fit the profile", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancel = null;
            CancelButton.IsEnabled = false;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cancel?.Cancel();

    private void ExportLut_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsFitted: true } p) return;
        var dialog = new SaveFileDialog
        {
            Title = "Export the conversion LUT",
            FileName = p.Name + ".cube",
            Filter = "3D LUT (*.cube)|*.cube",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        File.WriteAllText(dialog.FileName, CubeLut.Write(p.Lut!, p.LutSize,
            $"FilmOut {p.Name}: wanted scan values ({p.Model!.ScanEncoding}) to display code values"));
        Status($"Exported the LUT to {dialog.FileName}.");
    }

    // ---- Verification against example images ------------------------------------------------

    private VerificationSession? SelectedVerification =>
        VerificationList.SelectedItem as VerificationSession ?? Selected?.Verifications.LastOrDefault();

    /// <summary>Verification results measured with the conversion currently in use.</summary>
    private static List<VerificationSession> UsableVerifications(FilmStockProfile p) =>
        p.Verifications.Where(v => v.LutFingerprint == p.LutFingerprint && v.Samples.Count > 0).ToList();

    private void VerificationList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateVerificationInfo();

    private void UpdateVerificationInfo()
    {
        var p = Selected;
        var v = SelectedVerification;
        string refinement = p?.Refinement is { } r
            ? $"The conversion has been refined ({r.Rounds} round{(r.Rounds == 1 ? "" : "s")}, {r.Areas} areas, last {r.Applied:d MMM yyyy}). "
            : "";
        if (v is null)
        {
            VerificationReportText.Text = refinement + (p?.IsFitted == true ? "No checks yet." : "Fit the profile before checking it against your images.");
            return;
        }
        string stale = p is not null && v.LutFingerprint != p.LutFingerprint
            ? " This check was made with an earlier version of the conversion (before the latest fit or refinement), so it isn't used for refining."
            : "";
        VerificationReportText.Text = refinement + $"{v.Name}: {v.Images.Count} image(s). " +
            (v.Report is { } report ? report.Summary : v.Status + ".") + stale +
            (v.Folder is { } folder ? $"\nFrames and difference maps: {folder}" : "");
    }

    private async void MakeVerification_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsFitted: true } profile)
        {
            Status("Fit the profile first; verification frames are made through its conversion.");
            return;
        }
        var current = CurrentStation?.Invoke();
        if (current is null)
        {
            Status("Start the output first, so the frames match the screen and the camera gate.");
            return;
        }
        var (gate, station) = current.Value;

        var pick = new OpenFileDialog
        {
            Title = "Choose example images: how colour and exposure should look",
            Filter = "Images (*.tif, *.tiff, *.png, *.jpg)|*.tif;*.tiff;*.png;*.jpg;*.jpeg|All files|*.*",
            Multiselect = true,
        };
        if (pick.ShowDialog(Window.GetWindow(this)) != true) return;
        var files = pick.FileNames.OrderBy(f => f, NaturalSortComparer.Instance).ToList();
        if (files.Count > 255)
        {
            Status("A verification job holds at most 255 images.");
            return;
        }

        var dialog = new ChartOptionsWindow(profile, station.DisplayGamma, gate, files.Count) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var options = dialog.Options;
        var imageEncoding = dialog.ImageEncoding;
        string folder = dialog.Folder;
        var lut = profile.ToStockLut()!;
        string fingerprint = profile.LutFingerprint;

        SetBusy(true, "Making the verification frames…");
        var progress = new Progress<string>(t => WorkText.Text = t);
        try
        {
            var session = await Task.Run(() =>
            {
                var layout = Verification.Layout(options, gate, files.Count);
                Directory.CreateDirectory(folder);
                var (w, h) = ChartRenderer.ImageSize(layout);
                var images = new List<VerificationImage>();
                for (int i = 0; i < files.Count; i++)
                {
                    ((IProgress<string>)progress).Report($"Converting {System.IO.Path.GetFileName(files[i])} ({i + 1} of {files.Count})…");
                    var source = ImageDecoder.Decode(files[i]);
                    var frame = layout.Frames[i];
                    var (pixels, info) = Verification.Compose(layout, frame, source.Rgba64, source.Width, source.Height,
                        imageEncoding, lut, System.IO.Path.GetFileName(files[i]), files[i]);
                    ImageEncoder.SavePng48(System.IO.Path.Combine(folder, $"verify_{frame.Number:000}.png"), w, h, pixels);
                    images.Add(info);
                }
                return new VerificationSession
                {
                    Name = dialog.SessionName,
                    Folder = folder,
                    Layout = layout,
                    Images = images,
                    Station = station,
                    LutFingerprint = fingerprint,
                };
            });

            profile.Verifications.Add(session);
            Save(profile);

            var job = Job.Open(folder);
            job.Settings.Mode = ImageMode.CalibrationChart;
            job.Settings.Fit = FitMode.Fit;
            job.Settings.Scale = 1;
            job.Settings.OffsetX = job.Settings.OffsetY = 0;
            job.Settings.DefaultTimeSeconds = options.ReferenceSeconds;
            job.Settings.FilmStockId = profile.Id;
            job.Settings.FilmStockName = profile.Name;
            job.Settings.CalibrationSessionId = session.Id;
            job.Save();

            SetBusy(false);
            int flat = session.Images.Sum(i => i.Targets.Count(t => t >= 0) / 3);
            if (MessageBox.Show(Window.GetWindow(this),
                    $"Made {session.Images.Count} verification frames in\n{folder}\n\n" +
                    $"{flat} flat areas across them can be compared. Each frame is shown for the profile's reference time, " +
                    $"{ExposureMath.FormatSeconds(options.ReferenceSeconds)}. Shoot them in run mode, process and scan them as you did the charts, then choose Read verification scans.\n\n" +
                    "Open the verification job now?", "Verification frames made", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                OpenJobRequested?.Invoke(folder);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Couldn't make the verification frames", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ReadVerification_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } profile || SelectedVerification is not { } check)
        {
            Status("Make a verification job first.");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = $"Choose the scans of “{check.Name}”",
            Filter = "Scans (*.tif, *.tiff, *.png)|*.tif;*.tiff;*.png|All files|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var files = dialog.FileNames.OrderBy(f => f, NaturalSortComparer.Instance).ToList();
        bool orderIsFrames = files.Count == check.Layout.Frames.Count;
        string mapFolder = System.IO.Path.Combine(check.Folder ?? System.IO.Path.GetDirectoryName(files[0])!, "Difference maps");

        _cancel = new CancellationTokenSource();
        SetBusy(true, "Reading scans…");
        var progress = new Progress<string>(t => WorkText.Text = t);
        try
        {
            var token = _cancel.Token;
            var (samples, lines) = await Task.Run(() =>
            {
                var all = new List<VerificationSample>();
                var report = new List<string>();
                Directory.CreateDirectory(mapFolder);
                for (int i = 0; i < files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string name = System.IO.Path.GetFileName(files[i]);
                    ((IProgress<string>)progress).Report($"Reading {name} ({i + 1} of {files.Count})…");
                    try
                    {
                        var scan = ImageDecoder.Decode(files[i]);
                        var reading = Verification.Read(scan.Rgba64, scan.Width, scan.Height, check, profile.ScanMedium,
                            profile.ScanEncoding, name, orderIsFrames ? check.Layout.Frames[i].Number : null);
                        all.AddRange(reading.Samples);
                        if (reading.DifferenceMap is { } map)
                            ImageEncoder.SavePng48(System.IO.Path.Combine(mapFolder, System.IO.Path.GetFileNameWithoutExtension(name) + "-difference.png"),
                                reading.MapWidth, reading.MapHeight, map);
                        report.Add($"{name}: frame {reading.Frame}, {reading.Samples.Count} areas compared.");
                        report.AddRange(reading.Warnings.Take(4));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        report.Add($"{name}: {ex.Message}");
                    }
                }
                return (all, report);
            }, token);

            check.AddReadings(samples);
            check.Report = Verification.Summarize(check.Samples, profile.ScanEncoding, check.FramesRead);
            Save(profile);
            SetBusy(false);
            RefreshDetails();
            lines.Insert(0, check.Report.Summary + "\n");
            lines.Add($"\nDifference maps are in {mapFolder}.");
            ShowReport("Verification scans read", $"{check.Status}.", lines);
        }
        catch (OperationCanceledException)
        {
            SetBusy(false, "Cancelled.");
        }
        finally
        {
            _cancel = null;
            CancelButton.IsEnabled = false;
        }
    }

    private void ApplyRefinement_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsFitted: true } profile) return;
        var usable = UsableVerifications(profile);
        if (usable.Count == 0)
        {
            Status("Read the scans of a verification job made with the current conversion first.");
            return;
        }
        var samples = usable.SelectMany(v => v.Samples).ToList();
        if (MessageBox.Show(Window.GetWindow(this),
                $"Refine {profile.Name} using {samples.Count} measured areas from {usable.Count} check(s)?\n\n" +
                "The correction is smooth and only changes colours like the ones in your images; colours they don't contain stay as they are. " +
                "Shoot a new verification job afterwards to confirm the improvement. Remove refinements goes back to the fitted conversion.",
                "Apply refinement", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        profile.BaseLut ??= (float[])profile.Lut!.Clone();
        profile.Lut = Verification.Refine(profile.Lut!, profile.LutSize, samples);
        var before = profile.Refinement;
        profile.Refinement = new RefinementInfo
        {
            Applied = DateTime.Now,
            Rounds = (before?.Rounds ?? 0) + 1,
            Areas = (before?.Areas ?? 0) + samples.Count,
            Sessions = (before?.Sessions ?? new List<Guid>()).Concat(usable.Select(v => v.Id)).ToList(),
        };
        Save(profile, listChanged: true);
        Status($"Refined {profile.Name}. Jobs using it pick up the change straight away.");
    }

    private void RemoveRefinement_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { BaseLut: not null } profile) return;
        profile.Lut = profile.BaseLut;
        profile.BaseLut = null;
        profile.Refinement = null;
        Save(profile, listChanged: true);
        Status($"{profile.Name} is back to its fitted conversion.");
    }

    private void ShowReport(string title, string heading, List<string> lines)
    {
        const int MaxLines = 30;
        string body = string.Join("\n", lines.Take(MaxLines)) + (lines.Count > MaxLines ? $"\n…and {lines.Count - MaxLines} more." : "");
        MessageBox.Show(Window.GetWindow(this), heading + "\n\n" + body, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
