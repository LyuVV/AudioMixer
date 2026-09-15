using System.IO;
using System.Text.Json;

namespace AudioMixer;

public sealed class RowSettings
{
    public RowSettings() { }

    public RowSettings(string id, bool isEnabled, int volumePercent)
    {
        Id = id;
        IsEnabled = isEnabled;
        VolumePercent = volumePercent;
    }

    public string Id { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public int VolumePercent { get; set; } = 100;
}

public sealed class AppSettings
{
    public string? OutputDeviceId { get; set; }
    public int MasterVolume { get; set; } = 100;
    public bool PlaybackExpanded { get; set; } = true;
    public bool CaptureExpanded { get; set; } = true;
    public List<RowSettings> Rows { get; set; } = new();
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public string? WindowState { get; set; }
}

public static class SettingsStore
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioMixer", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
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
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}