using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;

namespace AudioMixer;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly ObservableCollection<DeviceRow> _renderRows = new();
    private readonly ObservableCollection<DeviceRow> _captureRows = new();
    private readonly ObservableCollection<MMDevice> _outputDevices = new();
    private readonly Dictionary<string, MMDevice> _devicesById = new();
    private readonly DispatcherTimer _monitorTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private MixingEngine? _engine;
    private bool _running;

    public MainWindow()
    {
        InitializeComponent();
        RenderList.ItemsSource = _renderRows;
        CaptureList.ItemsSource = _captureRows;
        OutputCombo.ItemsSource = _outputDevices;
        _monitorTimer.Tick += MonitorTick;
        _saveTimer.Tick += (_, _) => SaveSettingsNow();
        Closing += (_, _) => SaveSettingsNow();
        SourceInitialized += (_, _) => SetDarkTitleBar();

        RefreshDevices();
        ApplySettings(SettingsStore.Load());
    }

    private void SetDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch
        {
        }
    }

    private IEnumerable<DeviceRow> AllRows() => _renderRows.Concat(_captureRows);

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private DeviceRow AddRow(ObservableCollection<DeviceRow> list, DeviceRow row)
    {
        row.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != nameof(DeviceRow.Level))
                ScheduleSave();
        };
        list.Add(row);
        return row;
    }

    private void RefreshDevices()
    {
        try
        {
            _outputDevices.Clear();
            _renderRows.Clear();
            _captureRows.Clear();
            _devicesById.Clear();

            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                _outputDevices.Add(dev);
                _devicesById[dev.ID] = dev;
                AddRow(_renderRows, new DeviceRow(dev.ID, $"{dev.FriendlyName}  (speaker / loopback)", true));
            }

            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                _devicesById[dev.ID] = dev;
                AddRow(_captureRows, new DeviceRow(dev.ID, $"{dev.FriendlyName}  (microphone / input)", false));
            }

            OutputCombo.SelectedIndex = _outputDevices.Count > 0 ? 0 : -1;
            CaptureSection.Visibility = _captureRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var row in AllRows())
                row.SetLevelRaw(0);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Device enumeration error: {ex.Message}";
        }
    }

    private AppSettings BuildSettings() => new()
    {
        OutputDeviceId = (OutputCombo.SelectedItem as MMDevice)?.ID,
        MasterVolume = (int)Math.Round(MasterSlider.Value),
        Rows = AllRows().Select(r => new RowSettings(r.Id, r.IsEnabled, r.VolumePercent)).ToList(),
        Left = RestoreBounds.Left,
        Top = RestoreBounds.Top,
        Width = RestoreBounds.Width,
        Height = RestoreBounds.Height,
        WindowState = WindowState.ToString()
    };

    private void SaveSettingsNow() => SettingsStore.Save(BuildSettings());

    private void ApplySettings(AppSettings s)
    {
        if (s == null) return;

        if (s.MasterVolume >= 0 && s.MasterVolume <= 100)
            MasterSlider.Value = s.MasterVolume;

        if (!string.IsNullOrEmpty(s.OutputDeviceId))
            OutputCombo.SelectedItem = _outputDevices.FirstOrDefault(d => d.ID == s.OutputDeviceId);

        foreach (var rs in s.Rows)
        {
            var row = AllRows().FirstOrDefault(r => r.Id == rs.Id);
            if (row == null) continue;
            row.IsEnabled = rs.IsEnabled;
            row.VolumePercent = rs.VolumePercent;
        }

        var rect = new Rect(s.Left ?? 0, s.Top ?? 0, s.Width ?? 920, s.Height ?? 720);
        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (s.Width is >= 500 and <= 5000 && s.Height is >= 400 and <= 5000 && rect.IntersectsWith(screen))
        {
            Left = s.Left!.Value;
            Top = s.Top!.Value;
            Width = s.Width.Value;
            Height = s.Height.Value;
        }

        if (Enum.TryParse(s.WindowState, out WindowState ws) && ws != WindowState.Minimized)
            WindowState = ws;
    }

    private void MonitorTick(object? sender, EventArgs e)
    {
        if (_engine == null) return;

        foreach (var row in AllRows())
            row.NotifyLevelChanged();

        MasterMeterFill.Width = 90.0 * _engine.MasterPeak;

        var gaps = AllRows()
            .Where(r => r.StarvedBlocks > 0)
            .Select(r => $"{r.Name.Split(" (")[0]} {r.StarvedBlocks}");
        string gapsText = gaps.Any() ? string.Join(" · ", gaps) : "none";
        UnderrunText.Text = $"Output underruns: {_engine.Underruns} · Input gaps: {gapsText}";
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = BuildSettings();
        RefreshDevices();
        ApplySettings(settings);
        StatusText.Text = "Device list refreshed.";
    }

    private void OutputCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => ScheduleSave();

    private void ToggleRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
            StopMixing();
        else
            StartMixing();
    }

    private void SetRunButton(bool running)
    {
        if (running)
        {
            ToggleRunButton.Content = "Stop";
            ToggleRunButton.Style = (Style)Application.Current.Resources["StopButtonStyle"];
        }
        else
        {
            ToggleRunButton.Content = "Start";
            ToggleRunButton.Style = (Style)Application.Current.Resources["PrimaryButton"];
        }
    }

    private void StartMixing()
    {
        if (_running) return;

        if (OutputCombo.SelectedItem is not MMDevice output)
        {
            StatusText.Text = "Select an output device.";
            return;
        }

        var selected = AllRows().Where(r => r.IsEnabled).ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "Select at least one input device.";
            return;
        }

        var warnings = new List<string>();
        if (selected.Any(r => r.IsRender && r.Id == output.ID))
            warnings.Add("WARNING: the output device is also selected as an input - possible feedback!");

        MixFormatInfo formatInfo;
        try
        {
            formatInfo = new MixFormatInfo(output);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Output device format is not supported: {ex.Message}";
            return;
        }

        MediaFoundationApi.Startup();

        var channels = new List<(InputChannel Channel, DeviceRow Row)>();
        foreach (var row in selected)
        {
            if (!_devicesById.TryGetValue(row.Id, out var dev)) continue;
            try
            {
                var channel = new InputChannel(dev, row.IsRender, formatInfo.FloatFormat);
                row.FormatInfo = channel.SourceFormat.ToString();
                channels.Add((channel, row));
            }
            catch (Exception ex)
            {
                warnings.Add($"\"{row.Name}\" could not be opened: {ex.Message}");
            }
        }

        if (channels.Count == 0)
        {
            StatusText.Text = $"Could not open any input. {string.Join(" ", warnings)}";
            return;
        }

        try
        {
            var engine = new MixingEngine(output, formatInfo, channels);
            engine.MasterVolume = (float)(MasterSlider.Value / 100.0);
            engine.ChannelFailed += row => Dispatcher.BeginInvoke(() =>
            {
                StatusText.Text = $"{StatusText.Text} Device \"{row.Name}\" disconnected.";
            });
            engine.Start();

            _engine = engine;
            _running = true;
            foreach (var row in AllRows())
                row.SetLevelRaw(0);
            SetRunButton(true);
            _monitorTimer.Start();
            StatusText.Text = $"Mixing running: {channels.Count} input(s) → \"{output.FriendlyName}\". {string.Join(" ", warnings)}";
        }
        catch (Exception ex)
        {
            foreach (var (channel, _) in channels)
            {
                try { channel.Dispose(); } catch { }
            }
            StatusText.Text = $"Startup error: {ex.Message}";
        }
    }

    private void StopMixing()
    {
        if (!_running) return;

        _engine?.Dispose();
        _engine = null;
        _running = false;
        SetRunButton(false);
        _monitorTimer.Stop();
        MasterMeterFill.Width = 0;
        UnderrunText.Text = string.Empty;
        foreach (var row in AllRows())
        {
            row.SetLevelRaw(0);
            row.NotifyLevelChanged();
        }
        StatusText.Text = "Stopped.";
        ScheduleSave();
    }

    private void MasterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MasterPercent != null)
            MasterPercent.Text = ((int)Math.Round(MasterSlider.Value)).ToString();
        if (_engine != null)
            _engine.MasterVolume = (float)(MasterSlider.Value / 100.0);
        ScheduleSave();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_running)
            StopMixing();
        base.OnClosed(e);
    }
}