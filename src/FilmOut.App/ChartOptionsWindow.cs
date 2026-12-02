using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FilmOut.Core;
using Microsoft.Win32;

namespace FilmOut.App;

/// <summary>Settings for a new set of calibration charts.</summary>
public sealed class ChartOptionsWindow : Window
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly double _gamma;
    private readonly GateRect _gate;
    private readonly int _verificationImages;
    private readonly double _profileReference;
    private readonly ComboBox _encoding = new() { Width = 220 };
    private readonly TextBox _name = new() { Width = 360 };
    private readonly TextBox _aspect = new() { Width = 110 };
    private readonly TextBox _width = new() { Width = 90, TextAlignment = TextAlignment.Right };
    private readonly TextBlock _height = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly TextBox _reference = new() { Width = 90, Text = "1.000", TextAlignment = TextAlignment.Right };
    private readonly TextBox _factors = new() { Width = 200, Text = "0.25, 0.5, 2, 4" };
    private readonly ComboBox _repeats = new() { Width = 90 };
    private readonly TextBox _folder = new() { Width = 420 };
    private readonly TextBlock _fit = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)Application.Current.Resources["WarningBrush"] };

    /// <param name="verificationImages">When above zero, the dialog sets up a verification job for that many example images instead of charts.</param>
    public ChartOptionsWindow(FilmStockProfile profile, double displayGamma, GateRect gate, int verificationImages = 0)
    {
        _gamma = displayGamma;
        _gate = gate;
        _verificationImages = verificationImages;
        _profileReference = profile.Model?.ReferenceSeconds ?? 1;
        Title = Verifying ? $"Verification frames for {profile.Name}" : $"Charts for {profile.Name}";
        foreach (var (encoding, label) in new[] { (SourceEncoding.Srgb, "sRGB"), (SourceEncoding.Gamma22, "Gamma 2.2"), (SourceEncoding.Gamma24, "Gamma 2.4"), (SourceEncoding.Linear, "Linear") })
            _encoding.Items.Add(new ComboBoxItem { Content = label, Tag = encoding });
        _encoding.SelectedIndex = 0;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _name.Text = Verifying ? $"Check {DateTime.Now:d MMM yyyy}" : $"Charts {DateTime.Now:d MMM yyyy}";
        // Start from the camera gate's shape and pixel width; both can be changed freely.
        _aspect.Text = ChartDesignOptions.DescribeAspect(gate.Width, gate.Height);
        _width.Text = Math.Clamp(gate.Width, ChartDesignOptions.MinResolution, ChartDesignOptions.MaxResolution).ToString(Invariant);
        for (int i = 1; i <= 4; i++) _repeats.Items.Add(i);
        _repeats.SelectedItem = 2;
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string safe = string.Concat(profile.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        _folder.Text = Path.Combine(documents, "FilmOut", Verifying ? "Verification" : "Charts", $"{safe} {DateTime.Now:yyyy-MM-dd HHmm}");

        foreach (var box in new[] { _aspect, _width, _reference, _factors }) box.TextChanged += (_, _) => UpdateSummary();
        _repeats.SelectionChanged += (_, _) => UpdateSummary();

        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose where to put the chart job" };
            if (dialog.ShowDialog(this) == true)
                _folder.Text = Path.Combine(dialog.FolderName, Path.GetFileName(_folder.Text));
        };
        var useGate = new Button { Content = "Match the gate", Margin = new Thickness(10, 0, 0, 0) };
        useGate.Click += (_, _) =>
        {
            _aspect.Text = ChartDesignOptions.DescribeAspect(_gate.Width, _gate.Height);
            _width.Text = _gate.Width.ToString(Invariant);
        };

        var form = new Grid();
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddRow(form, "Session name", _name);
        AddRow(form, "Aspect ratio (horizontal:vertical)", Row(_aspect, useGate));
        AddRow(form, "Horizontal resolution (pixels)", Row(_width, _height));
        if (Verifying)
        {
            AddRow(form, "Example images are", _encoding);
            AddRow(form, "Verification job folder", Row(_folder, browse));
        }
        else
        {
            AddRow(form, "Reference time (s)", _reference);
            AddRow(form, "Reciprocity times (× reference)", _factors);
            AddRow(form, "Shoot each frame", _repeats);
            AddRow(form, "Chart job folder", Row(_folder, browse));
        }

        var make = new Button { Content = "Make charts", IsDefault = true, MinWidth = 110, Margin = new Thickness(0, 0, 8, 0) };
        make.Click += (_, _) => Accept();
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(make);
        buttons.Children.Add(cancel);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            MaxWidth = 680,
            Children =
            {
                new TextBlock
                {
                    Text = Verifying
                        ? $"Each of the {verificationImages} example images is converted through this profile and placed in a frame with markers and a frame number, " +
                          $"shown for the profile's reference time ({_profileReference.ToString("0.###", Invariant)} s). Use the same frame shape and size you shoot real images at. " +
                          "Only areas that are flat in the originals are compared later, so include images with some even colour: skies, walls, skin, backgrounds."
                        : "Use the display time you'll usually shoot at as the reference time; the profile is most accurate around it. " +
                          "The reciprocity frames repeat the grey wedge at shorter and longer times, so the profile knows how the stock responds when images use other times. " +
                          "Shooting each frame twice averages out grain and processing variation.",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.75,
                    Margin = new Thickness(0, 0, 0, 12),
                },
                form,
                new Border { Height = 10 },
                _fit,
                new Border { Height = 6 },
                _summary,
                new Border { Height = 6 },
                _error,
                buttons,
            },
        };
        UpdateSummary();
    }

    public ChartDesignOptions Options { get; private set; } = new();
    public SourceEncoding ImageEncoding => _encoding.SelectedItem is ComboBoxItem { Tag: SourceEncoding e } ? e : SourceEncoding.Srgb;
    private bool Verifying => _verificationImages > 0;
    public string Folder => _folder.Text.Trim();
    public string SessionName => string.IsNullOrWhiteSpace(_name.Text) ? $"Charts {DateTime.Now:d MMM yyyy}" : _name.Text.Trim();

    private static StackPanel Row(params FrameworkElement[] items)
    {
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    private static void AddRow(Grid form, string label, FrameworkElement field)
    {
        int row = form.RowDefinitions.Count;
        form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 16, 4) };
        field.Margin = new Thickness(0, 4, 0, 4);
        field.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetRow(text, row);
        Grid.SetRow(field, row);
        Grid.SetColumn(field, 1);
        form.Children.Add(text);
        form.Children.Add(field);
    }

    private bool TryRead(out ChartDesignOptions options, out string problem)
    {
        options = new ChartDesignOptions { DisplayGamma = _gamma };
        problem = "";
        if (!ChartDesignOptions.TryParseAspect(_aspect.Text, out double aw, out double ah))
        {
            problem = "Enter the aspect ratio as two numbers, horizontal then vertical, such as 16:9 or 1.85:1.";
            return false;
        }
        if (!int.TryParse(_width.Text.Trim(), NumberStyles.Integer, Invariant, out int width))
        {
            problem = "Enter the horizontal resolution as a whole number of pixels.";
            return false;
        }
        double reference = _profileReference;
        if (!Verifying && !ExposureMath.TryParseSeconds(_reference.Text, out reference))
        {
            problem = "Enter the reference time in seconds.";
            return false;
        }
        var factors = new List<double>();
        foreach (var part in Verifying ? Array.Empty<string>() : _factors.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, Invariant, out double f) || f <= 0 || f > 100)
            {
                problem = $"“{part}” isn't a usable multiple of the reference time.";
                return false;
            }
            factors.Add(f);
        }
        options.AspectWidth = aw;
        options.AspectHeight = ah;
        options.HorizontalResolution = width;
        options.ReferenceSeconds = Math.Round(reference, 4);
        options.ReciprocityFactors = factors.ToArray();
        options.Repeats = Verifying ? 1 : _repeats.SelectedItem is int r ? r : 2;
        if (options.Problem() is { } p)
        {
            problem = p;
            return false;
        }
        return true;
    }

    private void UpdateSummary()
    {
        if (!TryRead(out var o, out string problem))
        {
            _height.Text = "";
            _fit.Text = "";
            _summary.Text = problem;
            return;
        }

        var plan = ChartDesigner.Plan(o);
        _height.Text = $"× {plan.Height} pixels vertical";

        // How the chart sits in the camera gate (chart jobs fit the image inside the gate).
        double chartRatio = (double)plan.Width / plan.Height, gateRatio = (double)_gate.Width / _gate.Height;
        double scale = Math.Min((double)_gate.Width / plan.Width, (double)_gate.Height / plan.Height);
        int shownW = (int)Math.Round(plan.Width * scale), shownH = (int)Math.Round(plan.Height * scale);
        string placement = Math.Abs(chartRatio / gateRatio - 1) < 0.005
            ? "the same shape as the camera gate, so it fills the gate"
            : chartRatio > gateRatio
                ? "wider than the camera gate, so it fills the gate's width with black above and below"
                : "narrower than the camera gate, so it fills the gate's height with black at the sides";
        _fit.Text = $"{(Verifying ? "Each frame" : "The chart")} is {ChartDesignOptions.DescribeAspect(o.AspectWidth, o.AspectHeight)}, {placement}. " +
                    $"It's shown {shownW} × {shownH} screen pixels" + (Math.Abs(scale - 1) > 0.001 ? $" (scaled {scale.ToString("0.###", Invariant)}×)." : ".") +
                    $" Scans can be cropped by up to {ChartGeometry.CropTolerance:P0} of the chart's width or height on any side.";
        if (Verifying)
        {
            _summary.Text = $"{_verificationImages} frames to shoot, {ExposureMath.FormatDuration(_verificationImages * o.ReferenceSeconds)} of exposure in total. " +
                            "Scans are compared area by area, never pixel by pixel.";
            return;
        }
        _summary.Text = $"{plan.TotalFrames} frames to shoot, {ExposureMath.FormatDuration(plan.TotalSeconds)} of exposure in total. " +
                        $"Each frame has a {plan.Columns} × {plan.Rows} grid ({plan.PatchesPerFrame} patches plus 4 grey anchors); " +
                        $"{plan.MainFrames} main frames cover the grey scale, each primary on its own, and mixed colours.";
    }

    private void Accept()
    {
        if (!TryRead(out var o, out string problem))
        {
            _error.Text = problem;
            return;
        }
        if (Folder.Length == 0)
        {
            _error.Text = "Choose a folder for the chart job.";
            return;
        }
        if (Directory.Exists(Folder) && Directory.EnumerateFileSystemEntries(Folder).Any())
        {
            _error.Text = "That folder isn't empty. Choose a new folder for the charts.";
            return;
        }
        Options = o;
        DialogResult = true;
    }
}
