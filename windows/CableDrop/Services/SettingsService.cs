using System.IO;
using System.Text.Json;

namespace CableDrop.Services;

public sealed class AppSettings
{
    public string DestinationFolder { get; set; } = SettingsService.GetDefaultDestinationFolder();
}

public static class SettingsService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CableDrop");

    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.json");

    public static string GetDefaultDestinationFolder()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string downloads = Path.Combine(userProfile, "Downloads", "CableDrop");
        return downloads;
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                string json = File.ReadAllText(SettingsFile);
                var parsed = JsonSerializer.Deserialize<AppSettings>(json);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.DestinationFolder))
                {
                    Directory.CreateDirectory(parsed.DestinationFolder);
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall back to default settings if settings file is unreadable.
        }

        var defaults = new AppSettings();
        Directory.CreateDirectory(defaults.DestinationFolder);
        return defaults;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFile, json);
        }
        catch
        {
            // Ignore non-fatal settings write errors.
        }
    }
}