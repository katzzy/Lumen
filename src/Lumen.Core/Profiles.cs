using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Lumen.Core;

public enum Parity { None, Odd, Even, Mark, Space }
public enum StopBits { One, OneAndHalf, Two }
public enum FlowControl { None, RtsCts, XonXoff, DtrDsr }
public record SerialSettings(int Baud = 115200, int DataBits = 8, Parity Parity = Parity.None,
    StopBits StopBits = StopBits.One, FlowControl Flow = FlowControl.None, bool Dtr = true, bool Rts = true)
{
    public void Validate()
    {
        if (Baud is < 1 or > 16_000_000 || DataBits is < 5 or > 8 ||
            !Enum.IsDefined(Parity) || !Enum.IsDefined(StopBits) || !Enum.IsDefined(Flow) ||
            (DataBits == 5 && StopBits == StopBits.Two) || (DataBits != 5 && StopBits == StopBits.OneAndHalf))
            throw new ArgumentException("Invalid serial settings.");
    }
}

public record QuickCommand(string Name, string Text);
public record HighlightRule(string Pattern, string Color)
{
    public static void ValidateAll(HighlightRule[] rules)
    {
        if (rules.Length > 32) throw new ArgumentException("A session supports up to 32 highlight rules.");
        foreach (var rule in rules)
        {
            if (rule is null || rule.Color is not { Length: 7 } || rule.Color[0] != '#' ||
                !rule.Color.Skip(1).All(Uri.IsHexDigit))
                throw new FormatException("Use #RRGGBB for highlight colors.");
            if (rule.Pattern is not { Length: >= 1 and <= 256 })
                throw new FormatException("Use 1–256 characters in a highlight expression.");
            _ = new Regex(rule.Pattern, RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(20));
        }
    }
}
public record SessionProfile(string Name = "New session", string Port = "", SerialSettings? Serial = null,
    string Encoding = "UTF-8", string Newline = "CRLF", bool Reconnect = true, int History = 5000,
    int PasteDelayMs = 0, string Echo = "", QuickCommand[]? Commands = null, HighlightRule[]? Highlights = null,
    SshEndpoint? Ssh = null, Guid Id = default)
{
    public SerialSettings Settings => Serial ?? new();
    public void Validate()
    {
        Settings.Validate();
        Ssh?.Validate();
        _ = TerminalEncoding.Get(Encoding);
        _ = TerminalInput.Ending(Newline);
        if (string.IsNullOrWhiteSpace(Name) || Port is null || Echo is null ||
            History is < 0 or > 50_000 || PasteDelayMs is < 0 or > 60_000 ||
            Commands?.Any(x => x is null || string.IsNullOrWhiteSpace(x.Name) || x.Text is null) == true)
            throw new ArgumentException("Invalid session profile.");
        HighlightRule.ValidateAll(Highlights ?? []);
    }
}

public static class TerminalEncoding
{
    static TerminalEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static Encoding Get(string name) => name switch
    {
        "UTF-8" => new UTF8Encoding(false),
        "GB18030" => Encoding.GetEncoding(54936),
        _ => throw new ArgumentException("Invalid terminal encoding.")
    };
}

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
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < profiles.Length; i++)
            {
                var item = profiles[i] ?? throw new InvalidDataException("Null profile.");
                item.Validate();
                if (item.Id == Guid.Empty) item = item with { Id = LegacyId(item.Name) };
                if (!ids.Add(item.Id) || !names.Add(item.Name))
                    throw new InvalidDataException("Duplicate saved profile identity or name.");
                profiles[i] = item;
            }
            return profiles;
        }
        catch (FileNotFoundException) { throw; }
        catch (DirectoryNotFoundException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException or FormatException or InvalidDataException)
        { throw new ProfileReadException(path, ex); }
    }

    private static Guid LegacyId(string name) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())).AsSpan(0, 16));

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
        await using var lease = await AcquireAsync(path + ".lock").ConfigureAwait(false);
        var current = await LoadSavedAsync(path).ConfigureAwait(false);
        var next = edit(current);
        await SaveAsync(path, next).ConfigureAwait(false);
        return next;
    }

    private static async Task<FileStream> AcquireAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
            {
                try { await Task.Delay(50, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw new IOException("The saved profiles are busy. Try again.", ex); }
            }
        }
    }

    public static async Task SaveAsync(string path, SessionProfile[] profiles)
    {
        foreach (var profile in profiles)
            profile.Validate();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 8192, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(output, profiles, Json);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

public static class TerminalInput
{
    public static string Ending(string setting) => setting switch
    {
        "CRLF" => "\r\n", "CR" => "\r", "LF" => "\n", "None" => "",
        _ => throw new ArgumentException("Invalid newline setting.")
    };

    public static string? Key(string key, bool applicationCursor, bool backspaceAsDelete = true)
    {
        string cursor = applicationCursor ? "\x1bO" : "\x1b[";
        return key switch
        {
            "Up" => cursor + "A", "Down" => cursor + "B", "Right" => cursor + "C", "Left" => cursor + "D",
            "Home" => cursor + "H", "End" => cursor + "F", "Insert" => "\x1b[2~", "Delete" => "\x1b[3~",
            "PageUp" => "\x1b[5~", "PageDown" => "\x1b[6~", "Back" => backspaceAsDelete ? "\x7f" : "\b",
            "Tab" => "\t", "Escape" => "\x1b", "F1" => "\x1bOP", "F2" => "\x1bOQ", "F3" => "\x1bOR",
            "F4" => "\x1bOS", "F5" => "\x1b[15~", "F6" => "\x1b[17~", "F7" => "\x1b[18~",
            "F8" => "\x1b[19~", "F9" => "\x1b[20~", "F10" => "\x1b[21~", "F11" => "\x1b[23~", "F12" => "\x1b[24~",
            _ => null
        };
    }

    public static byte[] ParseHex(string text) => Convert.FromHexString(
        string.Concat(text.Where(c => !char.IsWhiteSpace(c))));
}
