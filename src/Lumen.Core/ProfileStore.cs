using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lumen.Core;

public sealed class ProfileReadException(string path, Exception cause)
    : IOException($"Could not load saved profiles from {path}. {cause.Message}", cause);

public static class ProfileStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static async Task<SessionProfile[]> LoadAsync(string path)
    {
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                8192, FileOptions.Asynchronous);
            var profiles = await JsonSerializer.DeserializeAsync<SessionProfile[]>(input, Json).ConfigureAwait(false)
                ?? throw new InvalidDataException("The profile file is empty.");
            return ValidateProfiles(profiles);
        }
        catch (FileNotFoundException) { throw; }
        catch (DirectoryNotFoundException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException or FormatException or InvalidDataException)
        { throw new ProfileReadException(path, ex); }
    }

    private static Guid LegacyId(string name) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())).AsSpan(0, 16));

    private static SessionProfile[] ValidateProfiles(SessionProfile[] profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var validated = new SessionProfile[profiles.Length];
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < profiles.Length; i++)
        {
            var item = profiles[i] ?? throw new InvalidDataException("Null profile.");
            item.Validate();
            if (item.Id == Guid.Empty) item = item with { Id = LegacyId(item.Name) };
            if (!ids.Add(item.Id) || !names.Add(item.Name))
                throw new InvalidDataException("Duplicate saved profile identity or name.");
            validated[i] = item;
        }
        return validated;
    }

    public static async Task<SessionProfile[]> LoadSavedAsync(string path)
    {
        try { return await LoadAsync(path).ConfigureAwait(false); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public static async Task<SessionProfile[]> UpdateAsync(string path, Func<SessionProfile[], SessionProfile[]> edit)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await FileLease.AcquireAsync(path, "The saved profiles are busy. Try again.").ConfigureAwait(false);
        var current = await LoadSavedAsync(path).ConfigureAwait(false);
        var next = ValidateProfiles(edit(current));
        await WriteAsync(path, next).ConfigureAwait(false);
        return next;
    }

    public static async Task SaveAsync(string path, SessionProfile[] profiles) =>
        await WriteAsync(path, ValidateProfiles(profiles)).ConfigureAwait(false);

    private static async Task WriteAsync(string path, SessionProfile[] profiles)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 8192, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(output, profiles, Json).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
