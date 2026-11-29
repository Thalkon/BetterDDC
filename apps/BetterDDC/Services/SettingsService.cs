using System.IO;
using System.Text.Json;

namespace BetterDDC.Services;

public sealed class AppSettings
{
    public bool InterceptMediaVolumeKeys { get; set; } = true;
    public bool InterceptBrightnessKeys { get; set; } = true;
    public bool SyncBrightnessAcrossMonitors { get; set; } = false;
    public bool ShowOsd { get; set; } = true;
    public bool FixVolumeScale100 { get; set; } = true;
    public int StepSize { get; set; } = 5;
}

public static class SettingsService
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BetterDDC",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }
}
