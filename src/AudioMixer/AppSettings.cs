using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMixer;

public enum UpdateCheckMode
{
    Manual,
    OnStartup,
    Interval
}

public sealed class RowSettings
{
    public RowSettings() { }

    public RowSettings(string id, string name, bool isEnabled, int volumePercent, string label = "")
    {
        Id = id;
        Name = name;
        IsEnabled = isEnabled;
        VolumePercent = volumePercent;
        Label = label;
    }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsEnabled { get; set; }
    public int VolumePercent { get; set; } = 100;
    public string Label { get; set; } = "";
}

public sealed class AppSettings
{
    public string? OutputDeviceId { get; set; }
    public string? OutputDeviceName { get; set; }
    public int MasterVolume { get; set; } = 100;
    public bool PlaybackExpanded { get; set; } = true;
    public bool CaptureExpanded { get; set; } = true;
    public List<RowSettings> Rows { get; set; } = new();
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public string? WindowState { get; set; }
    public UpdateCheckMode UpdateCheckMode { get; set; } = UpdateCheckMode.OnStartup;
    public int UpdateCheckIntervalMinutes { get; set; } = 60;
    public bool UpdateNotifications { get; set; } = true;
    public string LastNotifiedUpdate { get; set; } = "";
    public string UpdateDownloadFolder { get; set; } = "";
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    private static string LegacyFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioMixer", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath) && File.Exists(LegacyFilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(LegacyFilePath), SerializerOptions) ?? new AppSettings();
            if (!File.Exists(FilePath)) return new AppSettings();
            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, SerializerOptions));
        }
        catch
        {
        }
    }
}