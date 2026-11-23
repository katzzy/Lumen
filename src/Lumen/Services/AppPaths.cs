using System.IO;

namespace Lumen.Services;

public static class AppPaths
{
    private const string PortableFlagName = "portable.flag";
    private const string PortableDataName = "data";

    private static string? _dataDir;
    private static bool _ensured;

    public static string ExeDirectory => AppContext.BaseDirectory;

    public static bool IsPortable =>
        File.Exists(Path.Combine(ExeDirectory, PortableFlagName)) ||
        Directory.Exists(Path.Combine(ExeDirectory, PortableDataName));

    /// <summary>
    /// Directory that holds settings.json / sessions.json. Computing it has no
    /// side effects on purpose: creating a directory here would flip
    /// <see cref="IsPortable"/> on the next start and make a read-only install
    /// throw from a property getter.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            if (_dataDir is not null) return _dataDir;

            if (IsPortable)
            {
                _dataDir = Path.Combine(ExeDirectory, PortableDataName);
                return _dataDir;
            }

            _dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumen");
            return _dataDir;
        }
    }

    /// <summary>Creates the data directory (with a fallback) before a write.</summary>
    public static string EnsureDataDirectory()
    {
        var requested = DataDirectory;
        if (_ensured) return requested;

        try
        {
            Directory.CreateDirectory(requested);
            _ensured = true;
            return requested;
        }
        catch (Exception ex)
        {
            App.LogError("data directory", ex);
        }

        // Do not fall back to <exe>\data: creating that directory silently turns
        // the next start into portable mode.
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen");
        try
        {
            Directory.CreateDirectory(fallback);
            _dataDir = fallback;
            _ensured = true;
            return fallback;
        }
        catch (Exception ex)
        {
            App.LogError("data directory fallback", ex);
            _dataDir = requested;
            return requested;
        }
    }

    public static string SessionsFile => Path.Combine(DataDirectory, "sessions.json");
    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string CrashLogFile => Path.Combine(DataDirectory, "lumen.log");

    public static string DefaultLogRoot => IsPortable
        ? Path.Combine(ExeDirectory, "logs")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Lumen Logs");

    public static string EnsureLogRoot(string? configured)
    {
        var dir = string.IsNullOrWhiteSpace(configured) ? DefaultLogRoot : configured.Trim();
        // A relative configured root must not depend on the process working directory.
        if (!Path.IsPathRooted(dir)) dir = Path.Combine(DataDirectory, dir);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
