using System.IO;

namespace Lumen.Tests;

/// <summary>
/// Writable temp directory: confined/container environments can expose a %TEMP%
/// the process may not be able to write to, so a folder next to the test binary
/// is used as a fallback.
/// </summary>
internal static class TestTemp
{
    private static readonly Lazy<string> Root = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string RootPath => Root.Value;

    public static string NewFile(string prefix, string extension) =>
        System.IO.Path.Combine(RootPath, $"{prefix}-{Guid.NewGuid():N}{extension}");

    private static string Probe()
    {
        string[] candidates =
        {
            System.IO.Path.GetTempPath(),
            System.IO.Path.Combine(AppContext.BaseDirectory, "tmp")
        };

        foreach (string candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                string probe = System.IO.Path.Combine(candidate, "lumen-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return candidate;
            }
            catch (Exception)
            {
                // try the next candidate
            }
        }

        return AppContext.BaseDirectory;
    }
}

/// <summary>
/// A uniquely named directory under <see cref="TestTemp"/> that is removed on dispose.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory(string prefix)
    {
        FullPath = System.IO.Path.Combine(TestTemp.RootPath, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(FullPath);
    }

    public string FullPath { get; }

    public string File(string name) => System.IO.Path.Combine(FullPath, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(FullPath, true);
        }
        catch
        {
            // best effort
        }
    }
}
