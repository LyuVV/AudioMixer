using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AudioMixer;

public sealed class DeviceRow : INotifyPropertyChanged
{
    private bool _isEnabled;
    private int _volumePercent = 100;
    private string _formatInfo = "";
    private string _label = "";

    public DeviceRow(string id, string name, bool isRender)
    {
        Id = id;
        Name = name;
        Label = name;
        IsRender = isRender;
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsRender { get; }
    public bool IsLoopback => IsRender;

    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Name : Label;

    public string Label
    {
        get => _label;
        set
        {
            if (_label == value) return;
            _label = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Tooltip));
        }
    }

    public long StarvedBlocks;

    private float _level;

    public float Level => _level;

    public void SetLevelRaw(float value) => _level = value;

    internal void NotifyLevelChanged() => OnPropertyChanged(nameof(Level));

    public string FormatInfo
    {
        get => _formatInfo;
        set { _formatInfo = value; OnPropertyChanged(); OnPropertyChanged(nameof(Tooltip)); }
    }

    public string Tooltip => string.IsNullOrEmpty(FormatInfo) ? DisplayName : $"{DisplayName}\nCapture format: {FormatInfo}";

    public bool IsEnabled
    {
        get => _isEnabled;
        set { _isEnabled = value; OnPropertyChanged(); }
    }

    public int VolumePercent
    {
        get => _volumePercent;
        set { _volumePercent = Math.Clamp(value, 0, 100); OnPropertyChanged(); }
    }

    public float Volume => _volumePercent / 100f;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
