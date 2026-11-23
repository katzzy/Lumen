using System.IO;
using System.Text;
using System.Text.Json;
using Lumen.Models;

namespace Lumen.Services;

public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Non-null when the last load had to fall back to defaults.</summary>
    public static string? LoadWarning { get; private set; }

    public static AppSettings Load() => LoadFrom(AppPaths.SettingsFile);

    public static AppSettings LoadFrom(string path)
    {
        LoadWarning = null;
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is not null)
            {
                settings.Normalize();
                return settings;
            }

            LoadWarning = "设置文件内容为空，已使用默认设置。";
        }
        catch (Exception ex)
        {
            App.LogError("settings load", ex);
            var backup = CorruptFile.Quarantine(path, "settings quarantine");
            LoadWarning = backup is null
                ? $"设置文件无法读取（{ex.Message}），已使用默认设置。"
                : $"设置文件无法读取，已备份为 {Path.GetFileName(backup)}，并恢复默认设置。";
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings) => SaveTo(AppPaths.SettingsFile, settings);

    public static void SaveTo(string path, AppSettings settings)
    {
        try
        {
            settings.Normalize();
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? AppPaths.EnsureDataDirectory());
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            App.LogError("settings save", ex);
        }
    }
}
