using System.IO;

namespace Lumen.Services;

/// <summary>
/// Keeps an unreadable JSON file instead of letting the next save overwrite it.
/// </summary>
internal static class CorruptFile
{
    /// <summary>
    /// Renames <paramref name="path"/> to <c>&lt;name&gt;.bad-&lt;timestamp&gt;</c>.
    /// Returns the backup path, or null when the file is missing or could not be moved.
    /// </summary>
    public static string? Quarantine(string path, string context)
    {
        if (!File.Exists(path)) return null;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = $"{path}.bad-{stamp}";
        int suffix = 2;
        while (File.Exists(backup))
        {
            // Two loads within the same second must not overwrite an earlier backup.
            backup = $"{path}.bad-{stamp}-{suffix++}";
        }

        try
        {
            File.Move(path, backup);
            return backup;
        }
        catch (Exception ex)
        {
            App.LogError(context, ex);
            return null;
        }
    }
}
