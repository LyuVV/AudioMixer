using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;

namespace AudioMixer;

public sealed class OutputDeviceOption : INotifyPropertyChanged
{
    private string _name;

    public static OutputDeviceOption SystemDefault { get; } = new("", "System default");

    public OutputDeviceOption(string id, string name)
    {
        Id = id;
        _name = name;
    }

    public string Id { get; }

    public string Name
    {
        get => _name;
        private set
        {
            if (_name == value) return;
            _name = value;
            OnPropertyChanged();
        }
    }

    public void SetName(string name) => Name = name;

    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AppSessionRow : INotifyPropertyChanged
{
    private SimpleAudioVolume? _volume;
    private bool _syncing;
    private int _volumePercent = 100;
    private bool _isMuted;
    private OutputDeviceOption? _selectedDevice;

    public AppSessionRow(uint processId, string displayName, ImageSource? icon)
    {
        ProcessId = processId;
        DisplayName = displayName;
        Icon = icon;
    }

    public uint ProcessId { get; }
    public string DisplayName { get; }
    public ImageSource? Icon { get; }

    public string OverrideDeviceId { get; set; } = "";

    public SimpleAudioVolume? Volume
    {
        get => _volume;
        set => _volume = value;
    }

    public ObservableCollection<OutputDeviceOption> Devices { get; set; } = new();

    public bool ApplyingDeviceChange { get; set; }

    public OutputDeviceOption? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (ReferenceEquals(_selectedDevice, value)) return;
            _selectedDevice = value;
            OnPropertyChanged();
        }
    }

    public int VolumePercent
    {
        get => _volumePercent;
        set
        {
            int v = Math.Clamp(value, 0, 100);
            if (_volumePercent == v) return;
            _volumePercent = v;
            if (!_syncing)
            {
                try
                {
                    if (_volume != null) _volume.Volume = v / 100f;
                }
                catch
                {
                }
            }
            OnPropertyChanged();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value) return;
            _isMuted = value;
            if (!_syncing)
            {
                try
                {
                    if (_volume != null) _volume.Mute = value;
                }
                catch
                {
                }
            }
            OnPropertyChanged();
        }
    }

    public void BeginSync() => _syncing = true;

    public void EndSync() => _syncing = false;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal static class AppIcon
{
    [DllImport("Shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, int nIcons);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static ImageSource? FromExecutable(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var small = new IntPtr[1];
            if (ExtractIconEx(path, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero)
            {
                ImageSource source = Imaging.CreateBitmapSourceFromHIcon(small[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                DestroyIcon(small[0]);
                return source;
            }
        }
        catch
        {
        }
        return null;
    }
}