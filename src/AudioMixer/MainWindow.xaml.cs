using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AppUp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.MediaFoundation;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AudioMixer;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    private const int MinUpdateIntervalMinutes = 1;
    private const int MaxUpdateIntervalMinutes = 10080;
    private const string ApplyUpdateScript = """
param(
    [Parameter(Mandatory = $true)][int]$WaitProcessId,
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$ExePath,
    [Parameter(Mandatory = $true)][string]$StagingDir
)
$ErrorActionPreference = 'Stop'
try {
    try { Remove-Item -LiteralPath (Join-Path $env:TEMP 'AudioMixerUpdateError.log') -Force -ErrorAction SilentlyContinue } catch {}
    while (Get-Process -Id $WaitProcessId -ErrorAction SilentlyContinue) {
        Start-Sleep -Milliseconds 250
    }
    Get-ChildItem -LiteralPath $StagingDir -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($StagingDir.Length).TrimStart([System.IO.Path]::DirectorySeparatorChar)
        $destination = Join-Path $AppDir $relative
        $destinationDir = Split-Path -Parent $destination
        if (-not (Test-Path -LiteralPath $destinationDir)) {
            New-Item -ItemType Directory -Path $destinationDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $_.FullName -Destination $destination -Force
    }
}
catch {
    try {
        Set-Content -LiteralPath (Join-Path $env:TEMP 'AudioMixerUpdateError.log') -Value $_.Exception.ToString() -Encoding UTF8
    } catch {}
}
finally {
    try {
        if (Test-Path -LiteralPath $ExePath) {
            Start-Process -FilePath $ExePath -WorkingDirectory $AppDir
        }
    } catch {}
    try { Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue } catch {}
}
""";
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly ObservableCollection<DeviceRow> _renderRows = new();
    private readonly ObservableCollection<DeviceRow> _captureRows = new();
    private readonly ObservableCollection<DeviceRow> _allDevices = new();
    private readonly ObservableCollection<OutputDeviceOption> _outputDevices = new();
    private readonly Dictionary<string, MMDevice> _devicesById = new();
    private string? _preferredOutputId;
    private string _defaultRenderId = "";
    private bool _suppressDeviceSync;
    private bool _suppressOutputListUpdate;
    private readonly DispatcherTimer _monitorTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _systemMeterTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private MixingEngine? _engine;
    private bool _running;
    private bool _playbackExpanded = true;
    private bool _captureExpanded = true;
    private AudioEndpointVolume? _systemVolume;
    private bool _syncingSystemVolume;
    private MMDevice? _defaultRenderDevice;
    private readonly ObservableCollection<AppSessionRow> _appRows = new();
    private readonly Dictionary<uint, AppSessionRow> _appRowByPid = new();
    private readonly ObservableCollection<OutputDeviceOption> _appOutputDevices = new();
    private readonly DispatcherTimer _appsRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };
    private readonly DispatcherTimer _updateTimer = new();
    private ServiceProvider? _updateServices;
    private IUpdater? _updater;
    private Forms.NotifyIcon? _trayIcon;
    private bool _checkingUpdates;
    private bool _downloadingUpdate;
    private bool _installingUpdate;
    private bool _suppressUpdateUi;
    private UpdateCheckMode _updateCheckMode = UpdateCheckMode.OnStartup;
    private int _updateCheckIntervalMinutes = 60;
    private bool _updateNotifications = true;
    private string _lastNotifiedUpdate = "";
    private string _updateDownloadFolder = "";
    private string _updateAssetPrefix = "";
    private string _updateRid = "";
    private ReleaseInfo? _availableUpdate;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Audio Device Mixer v{GetAppVersion()}";
        RenderList.ItemsSource = _renderRows;
        CaptureList.ItemsSource = _captureRows;
        DeviceEditList.ItemsSource = _allDevices;
        OutputCombo.ItemsSource = _outputDevices;
        AppList.ItemsSource = _appRows;
        UpdateModeCombo.ItemsSource = new[] { "Manually", "On startup", "At interval" };
        UpdateVersionText.Text = $"Installed version: {GetAppVersion()}";
        DragReorderBehavior.ItemsReordered += OnItemsReordered;
        _appsRefreshTimer.Tick += (_, _) => RefreshAppsTab();
        AppRoutingSupport.Text = PerAppAudioRouting.IsSupported
            ? "Per-app output device routing is available."
            : "Per-app output device routing is not supported on this Windows build.";
        _monitorTimer.Tick += MonitorTick;
        _systemMeterTimer.Tick += (_, _) => UpdateSystemMeter();
        _systemMeterTimer.Start();
        _saveTimer.Tick += (_, _) => SaveSettingsNow();
        _updateTimer.Tick += UpdateTimer_Tick;
        Closing += (_, _) => SaveSettingsNow();
        SourceInitialized += (_, _) => SetDarkTitleBar();
        Loaded += MainWindow_Loaded;

        InitializeUpdateServices();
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

    private IEnumerable<DeviceRow> AllRows() => _allDevices;

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private DeviceRow AddRow(ObservableCollection<DeviceRow> list, DeviceRow row)
    {
        row.PropertyChanged += (s, e) =>
        {
            if ((e.PropertyName is nameof(DeviceRow.IsEnabled) or nameof(DeviceRow.Label)) && !_suppressDeviceSync)
                SyncDeviceDependentLists();
            if (e.PropertyName != nameof(DeviceRow.Level))
                ScheduleSave();
        };
        list.Add(row);
        _allDevices.Add(row);
        return row;
    }

    private void SyncDeviceDependentLists()
    {
        RebuildOutputDevices();
        RefreshAppOutputNames();
    }

    private bool _syncingOrder;

    private void OnItemsReordered(object? sender, ItemsControl itemsControl)
    {
        if (_syncingOrder) return;
        _syncingOrder = true;
        try
        {
            if (ReferenceEquals(itemsControl, DeviceEditList))
            {
                _renderRows.Clear();
                _captureRows.Clear();
                foreach (var row in _allDevices)
                    (row.IsRender ? _renderRows : _captureRows).Add(row);
            }
            else
            {
                _allDevices.Clear();
                foreach (var row in _renderRows) _allDevices.Add(row);
                foreach (var row in _captureRows) _allDevices.Add(row);
            }
            RebuildOutputDevices();
            ScheduleSave();
        }
        finally
        {
            _syncingOrder = false;
        }
    }

    private void CopyDeviceId_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.CommandParameter is not string id || string.IsNullOrEmpty(id)) return;
        try
        {
            Clipboard.SetText(id);
        }
        catch
        {
        }
    }

    private void RebuildOutputDevices()
    {
        if (_suppressOutputListUpdate) return;
        _suppressOutputListUpdate = true;
        try
        {
            string? selectedId = _preferredOutputId ?? (OutputCombo.SelectedItem as OutputDeviceOption)?.Id;
            _outputDevices.Clear();
            foreach (var row in _renderRows)
            {
                if (row.IsEnabled || !_devicesById.ContainsKey(row.Id)) continue;
                _outputDevices.Add(new OutputDeviceOption(row.Id, row.DisplayName));
            }

            var selected = !string.IsNullOrEmpty(selectedId)
                ? _outputDevices.FirstOrDefault(o => string.Equals(o.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                : null;
            OutputCombo.SelectedItem = selected ?? _outputDevices.FirstOrDefault();
            _preferredOutputId = (OutputCombo.SelectedItem as OutputDeviceOption)?.Id;
        }
        finally
        {
            _suppressOutputListUpdate = false;
        }
    }

    private void RefreshAppOutputNames()
    {
        foreach (var option in _appOutputDevices)
        {
            if (string.IsNullOrEmpty(option.Id)) continue;
            var row = _allDevices.FirstOrDefault(r => r.Id == option.Id);
            if (row == null) continue;
            string suffix = string.Equals(option.Id, _defaultRenderId, StringComparison.OrdinalIgnoreCase)
                ? " (default)"
                : "";
            option.SetName((string.IsNullOrWhiteSpace(row.Label) ? row.Name : row.Label) + suffix);
        }
    }

    private void RefreshDevices()
    {
        _suppressDeviceSync = true;
        try
        {
            _renderRows.Clear();
            _captureRows.Clear();
            _allDevices.Clear();
            _devicesById.Clear();

            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                _devicesById[dev.ID] = dev;
                AddRow(_renderRows, new DeviceRow(dev.ID, dev.FriendlyName, true));
            }

            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                _devicesById[dev.ID] = dev;
                AddRow(_captureRows, new DeviceRow(dev.ID, dev.FriendlyName, false));
            }

            _defaultRenderDevice?.Dispose();
            _defaultRenderDevice = null;
            try
            {
                _defaultRenderDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch
            {
            }
            _defaultRenderId = _defaultRenderDevice?.ID ?? "";

            LinkSystemVolume(_defaultRenderDevice);
            CaptureSection.Visibility = _captureRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplySectionState(CapturePanel, CaptureRow, CaptureChevron, _captureRows.Count > 0 && _captureExpanded);

            foreach (var row in AllRows())
                row.SetLevelRaw(0);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Device enumeration error: {ex.Message}";
        }
        finally
        {
            _suppressDeviceSync = false;
            RebuildOutputDevices();
            RefreshAppOutputNames();
        }
    }

    private void ApplySectionState(FrameworkElement panel, RowDefinition row, TextBlock chevron, bool expanded)
    {
        panel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        row.Height = expanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        chevron.Text = expanded ? "▾" : "▸";
    }

    private void SectionHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(sender, PlaybackHeader))
        {
            _playbackExpanded = !_playbackExpanded;
            ApplySectionState(PlaybackPanel, PlaybackRow, PlaybackChevron, _playbackExpanded);
        }
        else if (ReferenceEquals(sender, CaptureSection))
        {
            _captureExpanded = !_captureExpanded;
            ApplySectionState(CapturePanel, CaptureRow, CaptureChevron, _captureExpanded);
        }
    }

    private void LinkSystemVolume(MMDevice? device)
    {
        try
        {
            if (_systemVolume != null)
            {
                _systemVolume.OnVolumeNotification -= OnSystemVolumeNotification;
                _systemVolume = null;
            }

            if (device == null)
            {
                _syncingSystemVolume = true;
                SystemVolumeSlider.Value = 0;
                _syncingSystemVolume = false;
                SystemVolumePercent.Text = "\u2013";
                SystemVolumeSlider.IsEnabled = false;
                return;
            }

            var volume = device.AudioEndpointVolume;
            _systemVolume = volume;
            volume.OnVolumeNotification += OnSystemVolumeNotification;
            SystemVolumeSlider.IsEnabled = true;
            SetSystemVolume(volume.MasterVolumeLevelScalar * 100.0);
        }
        catch
        {
            _systemVolume = null;
            _syncingSystemVolume = true;
            SystemVolumeSlider.Value = 0;
            _syncingSystemVolume = false;
            SystemVolumePercent.Text = "\u2013";
            SystemVolumeSlider.IsEnabled = false;
        }
    }

    private void SetSystemVolume(double percent)
    {
        _syncingSystemVolume = true;
        SystemVolumeSlider.Value = Math.Clamp(percent, 0, 100);
        _syncingSystemVolume = false;
        SystemVolumePercent.Text = ((int)Math.Round(percent)).ToString();
    }

    private void OnSystemVolumeNotification(AudioVolumeNotificationData data)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_systemVolume == null) return;
            SetSystemVolume(data.MasterVolume * 100.0);
        });

    private void SystemVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SystemVolumePercent != null)
            SystemVolumePercent.Text = ((int)Math.Round(SystemVolumeSlider.Value)).ToString();
        if (_syncingSystemVolume || _systemVolume == null) return;
        try
        {
            _systemVolume.MasterVolumeLevelScalar = (float)(SystemVolumeSlider.Value / 100.0);
        }
        catch
        {
        }
    }

    private void UpdateSystemMeter()
    {
        float peak = 0f;
        try
        {
            peak = _defaultRenderDevice?.AudioMeterInformation.MasterPeakValue ?? 0f;
        }
        catch
        {
        }
        SystemMeterFill.Width = 90.0 * ToLogScale(Math.Clamp(peak, 0f, 1f));
    }

    private static double ToLogScale(double level)
    {
        if (level <= 0) return 0;
        const double floorDb = -60.0;
        double db = 20.0 * Math.Log10(level);
        return Math.Clamp((db - floorDb) / -floorDb, 0.0, 1.0);
    }

    private DeviceRow? ResolveRow(RowSettings rs)
    {
        var match = _allDevices.FirstOrDefault(r => string.Equals(r.Id, rs.Id, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;

        string name = string.IsNullOrEmpty(rs.Name) ? rs.Label : rs.Name;
        if (string.IsNullOrEmpty(name)) return null;
        return _allDevices.FirstOrDefault(r =>
            string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.Label, name, StringComparison.OrdinalIgnoreCase));
    }

    private string? ResolveOutputId(AppSettings s)
    {
        if (string.IsNullOrEmpty(s.OutputDeviceId)) return null;
        if (_allDevices.Any(r => string.Equals(r.Id, s.OutputDeviceId, StringComparison.OrdinalIgnoreCase)))
            return s.OutputDeviceId;
        if (string.IsNullOrEmpty(s.OutputDeviceName)) return s.OutputDeviceId;
        var match = _allDevices.FirstOrDefault(r => r.IsRender &&
            string.Equals(r.Name, s.OutputDeviceName, StringComparison.OrdinalIgnoreCase));
        return match?.Id ?? s.OutputDeviceId;
    }

    private void ApplySavedOrder(AppSettings s)
    {
        var ordered = s.Rows.Select(ResolveRow).Where(r => r != null).Cast<DeviceRow>().ToList();
        var known = new HashSet<DeviceRow>(ordered);
        ordered.AddRange(_allDevices.Where(r => !known.Contains(r)));

        _allDevices.Clear();
        _renderRows.Clear();
        _captureRows.Clear();
        foreach (var row in ordered)
        {
            _allDevices.Add(row);
            (row.IsRender ? _renderRows : _captureRows).Add(row);
        }
    }

    private AppSettings BuildSettings()
    {
        var output = _allDevices.FirstOrDefault(r =>
            string.Equals(r.Id, _preferredOutputId, StringComparison.OrdinalIgnoreCase));
        return new AppSettings
        {
            OutputDeviceId = _preferredOutputId,
            OutputDeviceName = output?.Name,
            MasterVolume = (int)Math.Round(MasterSlider.Value),
            PlaybackExpanded = _playbackExpanded,
            CaptureExpanded = _captureExpanded,
            Rows = AllRows().Select(r => new RowSettings(r.Id, r.Name, r.IsEnabled, r.VolumePercent, r.Label)).ToList(),
            Left = RestoreBounds.Left,
            Top = RestoreBounds.Top,
            Width = RestoreBounds.Width,
            Height = RestoreBounds.Height,
            WindowState = WindowState.ToString(),
            UpdateCheckMode = _updateCheckMode,
            UpdateCheckIntervalMinutes = _updateCheckIntervalMinutes,
            UpdateNotifications = _updateNotifications,
            LastNotifiedUpdate = _lastNotifiedUpdate,
            UpdateDownloadFolder = NormalizeUpdateDownloadFolder(_updateDownloadFolder)
        };
    }

    private void SaveSettingsNow() => SettingsStore.Save(BuildSettings());

    private void ApplySettings(AppSettings s)
    {
        if (s == null) return;

        ApplyUpdateSettings(s);

        if (s.MasterVolume >= 0 && s.MasterVolume <= 100)
            MasterSlider.Value = s.MasterVolume;

        _playbackExpanded = s.PlaybackExpanded;
        _captureExpanded = s.CaptureExpanded;
        ApplySectionState(PlaybackPanel, PlaybackRow, PlaybackChevron, _playbackExpanded);
        ApplySectionState(CapturePanel, CaptureRow, CaptureChevron, _captureRows.Count > 0 && _captureExpanded);

        _preferredOutputId = ResolveOutputId(s);

        _suppressDeviceSync = true;
        try
        {
            foreach (var rs in s.Rows)
            {
                var row = ResolveRow(rs);
                if (row == null) continue;
                row.Label = string.IsNullOrEmpty(rs.Label) ? row.Name : rs.Label;
                row.IsEnabled = rs.IsEnabled;
                row.VolumePercent = rs.VolumePercent;
            }
        }
        finally
        {
            _suppressDeviceSync = false;
        }
        ApplySavedOrder(s);
        SyncDeviceDependentLists();

        var rect = new Rect(s.Left ?? 0, s.Top ?? 0, s.Width ?? 920, s.Height ?? 720);
        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (s.Width is > 0 && s.Height is > 0 && rect.IntersectsWith(screen))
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

        MasterMeterFill.Width = 90.0 * MeterWidthConverter.ScaleLevel(_engine.MasterPeak);

        var gaps = AllRows()
            .Where(r => r.StarvedBlocks > 0)
            .Select(r => $"{r.DisplayName} {r.StarvedBlocks}");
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

    private void VolumeMixerButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Environment.OSVersion.Version.Build >= 22000)
            {
                Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("sndvol.exe") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open Volume Mixer: {ex.Message}";
        }
    }

    private void OutputCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressOutputListUpdate) return;
        _preferredOutputId = (OutputCombo.SelectedItem as OutputDeviceOption)?.Id;
        ScheduleSave();
    }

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

        if (OutputCombo.SelectedItem is not OutputDeviceOption choice ||
            !_devicesById.TryGetValue(choice.Id, out var output))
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
                warnings.Add($"\"{row.DisplayName}\" could not be opened: {ex.Message}");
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
                StatusText.Text = $"{StatusText.Text} Device \"{row.DisplayName}\" disconnected.";
            });
            engine.Start();

            _engine = engine;
            _running = true;
            foreach (var row in AllRows())
                row.SetLevelRaw(0);
            SetRunButton(true);
            _monitorTimer.Start();
            StatusText.Text = $"Mixing running: {channels.Count} input(s) → \"{choice.Name}\". {string.Join(" ", warnings)}";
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

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs))
            return;

        if (ReferenceEquals(MainTabs.SelectedItem, AppsTab))
        {
            RefreshAppsTab();
            _appsRefreshTimer.Start();
        }
        else
        {
            _appsRefreshTimer.Stop();
        }
    }

    private void AppsRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAppsTab();
    }

    private void AppDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || combo.DataContext is not AppSessionRow row) return;
        if (row.ApplyingDeviceChange || row.SelectedDevice == null) return;

        string deviceId = row.SelectedDevice.Id;
        if (PerAppAudioRouting.SetDefaultForApp(row.ProcessId, deviceId))
        {
            row.OverrideDeviceId = deviceId;
            AppStatusText.Text = $"\"{row.DisplayName}\" output set to "
                               + (deviceId.Length == 0 ? "System default" : row.SelectedDevice.Name) + ".";
        }
        else
        {
            AppStatusText.Text = "Could not change the app output device.";
        }
    }

    private List<(uint Pid, AudioSessionControl Control)> EnumerateAppSessions()
    {
        var result = new List<(uint, AudioSessionControl)>();
        List<MMDevice> devices;
        try
        {
            devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        }
        catch
        {
            return result;
        }

        foreach (var device in devices)
        {
            try
            {
                var manager = device.AudioSessionManager;
                try
                {
                    manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        AudioSessionControl ctrl;
                        try
                        {
                            ctrl = sessions[i];
                        }
                        catch
                        {
                            continue;
                        }

                        try
                        {
                            if (ctrl.State == AudioSessionState.AudioSessionStateExpired)
                            {
                                ctrl.Dispose();
                                continue;
                            }
                            if (ctrl.IsSystemSoundsSession)
                            {
                                ctrl.Dispose();
                                continue;
                            }

                            uint pid;
                            try
                            {
                                pid = ctrl.GetProcessID;
                            }
                            catch
                            {
                                ctrl.Dispose();
                                continue;
                            }
                            if (pid == 0)
                            {
                                ctrl.Dispose();
                                continue;
                            }

                            result.Add((pid, ctrl));
                        }
                        catch
                        {
                            try { ctrl.Dispose(); } catch { }
                        }
                    }
                }
                finally
                {
                    manager.Dispose();
                }
            }
            catch
            {
            }
            finally
            {
                try { device.Dispose(); } catch { }
            }
        }
        return result;
    }

    private void RefreshOutputDeviceOptions()
    {
        foreach (var row in _appRows)
            row.ApplyingDeviceChange = true;
        try
        {
            string defaultId = "";
            try
            {
                defaultId = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
            }
            catch
            {
            }

            var byId = new Dictionary<string, OutputDeviceOption>(StringComparer.OrdinalIgnoreCase);
            _appOutputDevices.Clear();
            _appOutputDevices.Add(OutputDeviceOption.SystemDefault);

            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var row = _allDevices.FirstOrDefault(r => r.Id == dev.ID);
                string name = row != null && !string.IsNullOrWhiteSpace(row.Label) ? row.Label : dev.FriendlyName;
                if (string.Equals(dev.ID, defaultId, StringComparison.OrdinalIgnoreCase))
                    name += " (default)";
                var option = new OutputDeviceOption(dev.ID, name);
                byId[dev.ID] = option;
                _appOutputDevices.Add(option);
            }

            foreach (var row in _appRows)
            {
                row.SelectedDevice = byId.TryGetValue(row.OverrideDeviceId, out var match)
                    ? match
                    : OutputDeviceOption.SystemDefault;
            }
        }
        finally
        {
            foreach (var row in _appRows)
                row.ApplyingDeviceChange = false;
        }
    }

    private bool _refreshingApps;

    private void RefreshAppsTab()
    {
        if (_refreshingApps)
            return;
        _refreshingApps = true;
        try
        {
            RefreshOutputDeviceOptions();

            var sessions = EnumerateAppSessions();
            var seen = new HashSet<uint>();

            foreach (var (pid, ctrl) in sessions)
            {
                bool firstForPid = seen.Add(pid);
                try
                {
                    if (_appRowByPid.TryGetValue(pid, out var existing))
                    {
                        if (firstForPid)
                        {
                            existing.Volume = ctrl.SimpleAudioVolume;
                            existing.BeginSync();
                            try
                            {
                                var vol = ctrl.SimpleAudioVolume?.Volume;
                                if (vol.HasValue)
                                    existing.VolumePercent = (int)Math.Round(vol.Value * 100);
                                if (ctrl.SimpleAudioVolume is { } simpleVolume)
                                    existing.IsMuted = simpleVolume.Mute;
                            }
                            finally
                            {
                                existing.EndSync();
                            }
                        }
                        ctrl.Dispose();
                    }
                    else
                    {
                        var row = CreateAppRow(pid, ctrl);
                        _appRows.Add(row);
                        _appRowByPid[pid] = row;
                    }
                }
                catch
                {
                    try { ctrl.Dispose(); } catch { }
                }
            }

            foreach (var pid in _appRowByPid.Keys.ToList())
            {
                if (seen.Contains(pid)) continue;
                if (!IsProcessAlive(pid))
                {
                    if (_appRowByPid.Remove(pid, out var removed))
                        _appRows.Remove(removed);
                }
            }

            if (_appRows.Count == 0)
                AppStatusText.Text = "No applications are currently playing audio.";
            else if (string.IsNullOrEmpty(AppStatusText.Text))
                AppStatusText.Text = $"{_appRows.Count} active application(s). Pick an output device per app to route its sound.";
        }
        catch (Exception ex)
        {
            AppStatusText.Text = $"Apps refresh error: {ex.Message}";
        }
        finally
        {
            _refreshingApps = false;
        }
    }

    private AppSessionRow CreateAppRow(uint pid, AudioSessionControl ctrl)
    {
        string exePath = "";
        string name = "";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            try { exePath = process.MainModule?.FileName ?? ""; } catch { }
            name = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrEmpty(name)) name = process.ProcessName;
        }
        catch
        {
        }
        if (string.IsNullOrEmpty(name))
        {
            try { name = ctrl.DisplayName; } catch { }
        }
        if (string.IsNullOrEmpty(name)) name = $"PID {pid}";

        var row = new AppSessionRow(pid, name, AppIcon.FromExecutable(exePath))
        {
            Volume = ctrl.SimpleAudioVolume,
            Devices = _appOutputDevices,
            OverrideDeviceId = PerAppAudioRouting.GetDefaultForApp(pid) ?? ""
        };

        row.BeginSync();
        try
        {
            var vol = ctrl.SimpleAudioVolume?.Volume;
            if (vol.HasValue)
                row.VolumePercent = (int)Math.Round(vol.Value * 100);
            if (ctrl.SimpleAudioVolume is { } simpleVolume)
                row.IsMuted = simpleVolume.Mute;
        }
        finally
        {
            row.EndSync();
        }

        row.ApplyingDeviceChange = true;
        row.SelectedDevice = _appOutputDevices.FirstOrDefault(o => string.Equals(o.Id, row.OverrideDeviceId, StringComparison.OrdinalIgnoreCase))
                             ?? OutputDeviceOption.SystemDefault;
        row.ApplyingDeviceChange = false;

        ctrl.Dispose();
        return row;
    }

    private static bool IsProcessAlive(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetAppVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version == null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private void InitializeUpdateServices()
    {
        try
        {
            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Updater:CurrentVersion"] = GetAppVersion()
                })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAppUp(configuration);
            _updateAssetPrefix = configuration["Updater:AssetPrefix"] ?? "";
            _updateRid = configuration["Updater:Rid"] ?? "";
            _updateServices = services.BuildServiceProvider();
            _updater = _updateServices.GetRequiredService<IUpdater>();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Update configuration error: {ex.Message}";
        }
    }

    private void ApplyUpdateSettings(AppSettings s)
    {
        _updateCheckMode = Enum.IsDefined(s.UpdateCheckMode) ? s.UpdateCheckMode : UpdateCheckMode.OnStartup;
        _updateCheckIntervalMinutes = Math.Clamp(s.UpdateCheckIntervalMinutes, MinUpdateIntervalMinutes, MaxUpdateIntervalMinutes);
        _updateNotifications = s.UpdateNotifications;
        _lastNotifiedUpdate = s.LastNotifiedUpdate ?? "";
        _updateDownloadFolder = NormalizeUpdateDownloadFolder(s.UpdateDownloadFolder);
        _suppressUpdateUi = true;
        try
        {
            UpdateModeCombo.SelectedIndex = _updateCheckMode switch
            {
                UpdateCheckMode.Manual => 0,
                UpdateCheckMode.Interval => 2,
                _ => 1
            };
            UpdateIntervalBox.Text = _updateCheckIntervalMinutes.ToString();
            UpdateIntervalBox.IsEnabled = _updateCheckMode == UpdateCheckMode.Interval;
            UpdateDownloadFolderBox.Text = _updateDownloadFolder;
            UpdateNotifyCheckBox.IsChecked = _updateNotifications;
        }
        finally
        {
            _suppressUpdateUi = false;
        }
        ConfigureUpdateTimer();
        UpdateUpdateButtons();
    }

    private void ConfigureUpdateTimer()
    {
        _updateTimer.Stop();
        if (_updateCheckMode != UpdateCheckMode.Interval) return;
        _updateTimer.Interval = TimeSpan.FromMinutes(_updateCheckIntervalMinutes);
        _updateTimer.Start();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ReportPendingUpdateError();
        if (_updateCheckMode is UpdateCheckMode.OnStartup or UpdateCheckMode.Interval)
            _ = CheckForUpdatesAsync(manual: false);
    }

    private static string UpdateErrorLogPath => Path.Combine(Path.GetTempPath(), "AudioMixerUpdateError.log");

    private void ReportPendingUpdateError()
    {
        try
        {
            if (!File.Exists(UpdateErrorLogPath)) return;
            string details = File.ReadAllText(UpdateErrorLogPath).Trim();
            File.Delete(UpdateErrorLogPath);
            if (string.IsNullOrWhiteSpace(details)) return;
            if (details.Length > 400) details = details[..400] + "...";
            string message = $"The last update could not be installed: {details}";
            UpdateStatusText.Text = message;
            StatusText.Text = "The last update could not be installed. See Settings > Updates.";
        }
        catch
        {
        }
    }

    private void UpdateModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUpdateUi || UpdateModeCombo.SelectedIndex < 0) return;
        _updateCheckMode = UpdateModeCombo.SelectedIndex switch
        {
            0 => UpdateCheckMode.Manual,
            1 => UpdateCheckMode.OnStartup,
            _ => UpdateCheckMode.Interval
        };
        UpdateIntervalBox.IsEnabled = _updateCheckMode == UpdateCheckMode.Interval;
        ConfigureUpdateTimer();
        ScheduleSave();
    }

    private void UpdateIntervalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUpdateUi) return;
        if (!int.TryParse(UpdateIntervalBox.Text.Trim(), out int minutes)) return;
        if (minutes < MinUpdateIntervalMinutes || minutes > MaxUpdateIntervalMinutes) return;
        if (_updateCheckIntervalMinutes == minutes) return;
        _updateCheckIntervalMinutes = minutes;
        if (_updateCheckMode == UpdateCheckMode.Interval) ConfigureUpdateTimer();
        ScheduleSave();
    }

    private void UpdateIntervalBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUpdateUi) return;
        if (!int.TryParse(UpdateIntervalBox.Text.Trim(), out int minutes))
            minutes = _updateCheckIntervalMinutes;
        minutes = Math.Clamp(minutes, MinUpdateIntervalMinutes, MaxUpdateIntervalMinutes);
        bool changed = minutes != _updateCheckIntervalMinutes;
        _updateCheckIntervalMinutes = minutes;
        _suppressUpdateUi = true;
        try
        {
            UpdateIntervalBox.Text = minutes.ToString();
        }
        finally
        {
            _suppressUpdateUi = false;
        }
        if (changed)
        {
            if (_updateCheckMode == UpdateCheckMode.Interval) ConfigureUpdateTimer();
            ScheduleSave();
        }
    }

    private void UpdateNotifyCheckBox_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUpdateUi) return;
        _updateNotifications = UpdateNotifyCheckBox.IsChecked == true;
        ScheduleSave();
    }

    private void UpdateDownloadFolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUpdateUi) return;
        string value = UpdateDownloadFolderBox.Text.Trim();
        if (string.IsNullOrEmpty(value) || string.Equals(_updateDownloadFolder, value, StringComparison.Ordinal)) return;
        _updateDownloadFolder = value;
        ScheduleSave();
    }

    private void UpdateDownloadFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUpdateUi) return;
        string normalized = NormalizeUpdateDownloadFolder(UpdateDownloadFolderBox.Text);
        bool changed = !string.Equals(_updateDownloadFolder, normalized, StringComparison.Ordinal);
        _updateDownloadFolder = normalized;
        _suppressUpdateUi = true;
        try
        {
            UpdateDownloadFolderBox.Text = normalized;
        }
        finally
        {
            _suppressUpdateUi = false;
        }
        if (changed) ScheduleSave();
    }

    private void UpdateDownloadFolderBrowse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Choose update download folder",
                Multiselect = false
            };
            string current = NormalizeUpdateDownloadFolder(UpdateDownloadFolderBox.Text);
            if (Directory.Exists(current)) dialog.InitialDirectory = current;
            if (dialog.ShowDialog(this) != true) return;
            _updateDownloadFolder = dialog.FolderName;
            _suppressUpdateUi = true;
            try
            {
                UpdateDownloadFolderBox.Text = _updateDownloadFolder;
            }
            finally
            {
                _suppressUpdateUi = false;
            }
            ScheduleSave();
            UpdateStatusText.Text = $"Updates will be downloaded to {_updateDownloadFolder}.";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Could not choose download folder: {ex.Message}";
        }
    }

    private static string GetDefaultUpdateDownloadFolder()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMixer", "updates");

    private static string NormalizeUpdateDownloadFolder(string? folder)
    {
        string value = Environment.ExpandEnvironmentVariables(folder?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(value)) value = GetDefaultUpdateDownloadFolder();
        try
        {
            value = Path.GetFullPath(value);
        }
        catch
        {
        }
        return value;
    }

    private string ResolveUpdateRid()
    {
        if (!string.IsNullOrWhiteSpace(_updateRid)) return _updateRid;
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.X86 => "win-x86",
            Architecture.Arm64 => "win-arm64",
            Architecture.Arm => "win-arm",
            _ => ""
        };
    }

    private string? GetUpdateAssetName(ReleaseInfo release)
    {
        var candidates = release.Assets
            .Where(asset => !string.IsNullOrWhiteSpace(asset.Name))
            .ToList();
        if (!string.IsNullOrWhiteSpace(_updateAssetPrefix))
        {
            candidates = candidates
                .Where(asset => asset.Name.StartsWith(_updateAssetPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0) return null;
        }
        string rid = ResolveUpdateRid();
        if (!string.IsNullOrWhiteSpace(rid))
        {
            var match = candidates.FirstOrDefault(asset =>
                asset.Name.Contains(rid, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Name;
        }
        return candidates.FirstOrDefault()?.Name;
    }

    private static string? ResolveMainExecutablePath()
    {
        string assemblyName = Assembly.GetExecutingAssembly().GetName().Name ?? "AudioMixer";
        string exeName = assemblyName + ".exe";
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath) &&
            string.Equals(Path.GetFileName(processPath), exeName, StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }
        string candidate = Path.Combine(AppContext.BaseDirectory, exeName);
        return File.Exists(candidate) ? candidate : null;
    }

    private void UpdateUpdateButtons()
    {
        bool busy = _checkingUpdates || _downloadingUpdate || _installingUpdate;
        UpdateCheckButton.IsEnabled = !busy;
        UpdateInstallButton.IsEnabled = !busy && _availableUpdate != null;
    }

    private void UpdateTimer_Tick(object? sender, EventArgs e)
    {
        _ = CheckForUpdatesAsync(manual: false);
    }

    private async void UpdateCheckButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(manual: true);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdates || _downloadingUpdate || _installingUpdate) return;
        if (_updater == null)
        {
            const string error = "Updates are not configured. Check appsettings.json.";
            UpdateStatusText.Text = error;
            if (manual) StatusText.Text = error;
            return;
        }

        _checkingUpdates = true;
        UpdateUpdateButtons();
        if (manual) UpdateStatusText.Text = "Checking for updates...";
        try
        {
            var result = await _updater.CheckForUpdatesAsync(CancellationToken.None);
            if (!result.Succeeded)
            {
                string error = string.IsNullOrWhiteSpace(result.Message)
                    ? "Update check failed."
                    : $"Update check failed: {result.Message}";
                UpdateStatusText.Text = error;
                if (manual) StatusText.Text = error;
                return;
            }

            if (result.IsUpdateAvailable && result.LatestRelease != null)
            {
                _availableUpdate = result.LatestRelease;
                string version = _availableUpdate.TagName;
                string message = $"New version available: {version} (installed {result.CurrentVersion}).";
                UpdateStatusText.Text = message;
                StatusText.Text = message;
                if (_updateNotifications &&
                    !string.Equals(_lastNotifiedUpdate, version, StringComparison.OrdinalIgnoreCase))
                {
                    ShowUpdateNotification(version, result.CurrentVersion);
                    _lastNotifiedUpdate = version;
                    ScheduleSave();
                }
            }
            else
            {
                _availableUpdate = null;
                string message = string.IsNullOrWhiteSpace(result.Message)
                    ? $"You are up to date ({result.CurrentVersion})."
                    : result.Message;
                UpdateStatusText.Text = message;
                if (manual) StatusText.Text = message;
            }
        }
        catch (Exception ex)
        {
            string error = $"Update check failed: {ex.Message}";
            UpdateStatusText.Text = error;
            if (manual) StatusText.Text = error;
        }
        finally
        {
            _checkingUpdates = false;
            UpdateUpdateButtons();
        }
    }

    private async void UpdateInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updater == null || _availableUpdate == null ||
            _checkingUpdates || _downloadingUpdate || _installingUpdate) return;

        string version = _availableUpdate.TagName;
        string downloadFolder = NormalizeUpdateDownloadFolder(_updateDownloadFolder);
        _updateDownloadFolder = downloadFolder;
        _suppressUpdateUi = true;
        try
        {
            UpdateDownloadFolderBox.Text = downloadFolder;
        }
        finally
        {
            _suppressUpdateUi = false;
        }

        _downloadingUpdate = true;
        UpdateUpdateButtons();
        SaveSettingsNow();
        try
        {
            Directory.CreateDirectory(downloadFolder);
            string? assetName = GetUpdateAssetName(_availableUpdate);
            if (string.IsNullOrWhiteSpace(assetName))
            {
                UpdateStatusText.Text = "The release has no downloadable asset for this platform.";
                return;
            }
            string destinationPath = Path.Combine(downloadFolder, Path.GetFileName(assetName));

            UpdateStatusText.Text = "Downloading update...";
            StatusText.Text = UpdateStatusText.Text;
            var progress = new Progress<double>(value =>
            {
                int percent = (int)Math.Round(Math.Clamp(value, 0d, 1d) * 100d);
                UpdateStatusText.Text = $"Downloading update: {percent}%";
            });
            DownloadResult download = await _updater.DownloadAsync(
                version, destinationPath, progress, CancellationToken.None);
            if (!download.Succeeded)
            {
                UpdateStatusText.Text = $"Download failed: {download.Error}";
                StatusText.Text = UpdateStatusText.Text;
                return;
            }

            string downloadedPath = string.IsNullOrWhiteSpace(download.FilePath) ? destinationPath : download.FilePath;
            UpdateStatusText.Text = $"Downloaded {Path.GetFileName(downloadedPath)}. Preparing installation...";
            _downloadingUpdate = false;
            _installingUpdate = true;
            UpdateUpdateButtons();

            string stagingDir = Path.Combine(Path.GetTempPath(), "AudioMixerUpdate", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(stagingDir);
                if (string.Equals(Path.GetExtension(downloadedPath), ".zip", StringComparison.OrdinalIgnoreCase))
                    ZipFile.ExtractToDirectory(downloadedPath, stagingDir);
                else
                    File.Copy(downloadedPath, Path.Combine(stagingDir, Path.GetFileName(downloadedPath)));
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingDir);
                _installingUpdate = false;
                UpdateStatusText.Text = $"Could not prepare update: {ex.Message}";
                StatusText.Text = UpdateStatusText.Text;
                return;
            }

            string? exePath = ResolveMainExecutablePath();
            if (exePath == null)
            {
                TryDeleteDirectory(stagingDir);
                _installingUpdate = false;
                UpdateStatusText.Text = "Could not locate the application executable to restart.";
                StatusText.Text = UpdateStatusText.Text;
                return;
            }
            string appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            try
            {
                LaunchApplyUpdateHelper(stagingDir, appDir, exePath);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingDir);
                _installingUpdate = false;
                UpdateStatusText.Text = $"Could not start the installer: {ex.Message}";
                StatusText.Text = UpdateStatusText.Text;
                return;
            }

            UpdateStatusText.Text = $"Installing {version}. The application will restart...";
            StatusText.Text = UpdateStatusText.Text;
            SaveSettingsNow();
            Close();
        }
        catch (Exception ex)
        {
            _installingUpdate = false;
            UpdateStatusText.Text = $"Update failed: {ex.Message}";
            StatusText.Text = UpdateStatusText.Text;
        }
        finally
        {
            if (!_installingUpdate)
            {
                _downloadingUpdate = false;
                UpdateUpdateButtons();
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }

    private static void LaunchApplyUpdateHelper(string stagingDir, string appDir, string exePath)
    {
        string workDir = Path.Combine(Path.GetTempPath(), "AudioMixerUpdate");
        Directory.CreateDirectory(workDir);
        string scriptPath = Path.Combine(workDir, $"apply-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(scriptPath, ApplyUpdateScript, new UTF8Encoding(true));
        string powershellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellPath)) powershellPath = "powershell.exe";

        var startInfo = new ProcessStartInfo
        {
            FileName = powershellPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workDir
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("-WaitProcessId");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        startInfo.ArgumentList.Add("-AppDir");
        startInfo.ArgumentList.Add(appDir);
        startInfo.ArgumentList.Add("-ExePath");
        startInfo.ArgumentList.Add(exePath);
        startInfo.ArgumentList.Add("-StagingDir");
        startInfo.ArgumentList.Add(stagingDir);
        try
        {
            if (Process.Start(startInfo) == null)
                throw new InvalidOperationException("Installer process could not be started.");
        }
        catch
        {
            try { File.Delete(scriptPath); } catch { }
            throw;
        }
    }

    private void ShowUpdateNotification(string version, string currentVersion)
    {
        try
        {
            if (_trayIcon == null)
            {
                var notify = new Forms.NotifyIcon { Text = "Audio Device Mixer" };
                try
                {
                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exePath))
                        notify.Icon = Drawing.Icon.ExtractAssociatedIcon(exePath);
                }
                catch
                {
                }
                notify.Icon ??= Drawing.SystemIcons.Application;
                notify.Visible = true;
                notify.DoubleClick += (_, _) => Dispatcher.Invoke(() =>
                {
                    Show();
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    MainTabs.SelectedItem = SettingsTab;
                });
                _trayIcon = notify;
            }
            _trayIcon.ShowBalloonTip(
                10000,
                "Update available",
                $"Audio Device Mixer {version} is available (installed {currentVersion}).",
                Forms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _updateTimer.Stop();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _updateServices?.Dispose();
        _updateServices = null;
        _appsRefreshTimer.Stop();
        _systemMeterTimer.Stop();
        if (_systemVolume != null)
        {
            _systemVolume.OnVolumeNotification -= OnSystemVolumeNotification;
            _systemVolume = null;
        }
        _defaultRenderDevice?.Dispose();
        _defaultRenderDevice = null;
        if (_running)
            StopMixing();
        base.OnClosed(e);
    }
}