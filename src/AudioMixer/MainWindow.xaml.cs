using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.MediaFoundation;

namespace AudioMixer;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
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

    public MainWindow()
    {
        InitializeComponent();
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        Title = $"Audio Device Mixer v{version?.Major}.{version?.Minor}.{version?.Build}";
        RenderList.ItemsSource = _renderRows;
        CaptureList.ItemsSource = _captureRows;
        DeviceEditList.ItemsSource = _allDevices;
        OutputCombo.ItemsSource = _outputDevices;
        AppList.ItemsSource = _appRows;
        DragReorderBehavior.ItemsReordered += OnItemsReordered;
        _appsRefreshTimer.Tick += (_, _) => RefreshAppsTab();
        AppRoutingSupport.Text = PerAppAudioRouting.IsSupported
            ? "Per-app output device routing is available."
            : "Per-app output device routing is not supported on this Windows build.";
        _monitorTimer.Tick += MonitorTick;
        _systemMeterTimer.Tick += (_, _) => UpdateSystemMeter();
        _systemMeterTimer.Start();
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
            WindowState = WindowState.ToString()
        };
    }

    private void SaveSettingsNow() => SettingsStore.Save(BuildSettings());

    private void ApplySettings(AppSettings s)
    {
        if (s == null) return;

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

    protected override void OnClosed(EventArgs e)
    {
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