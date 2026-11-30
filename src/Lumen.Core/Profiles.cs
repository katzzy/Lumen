using System.Text.RegularExpressions;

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
            !Enum.IsDefined(Parity) || !Enum.IsDefined(StopBits) || !Enum.IsDefined(Flow))
            throw new ArgumentException("Invalid serial settings.");
        if (DataBits == 5 && StopBits == StopBits.Two)
            throw new ArgumentException("With 5 data bits, select 1 or 1.5 stop bits.");
        if (DataBits != 5 && StopBits == StopBits.OneAndHalf)
            throw new ArgumentException("1.5 stop bits require 5 data bits.");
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
            _ = rule.CreateMatcher();
        }
    }

    public Regex CreateMatcher() =>
        new(Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(20));
}
public record SessionProfile(string Name = "New session", string Port = "", SerialSettings? Serial = null,
    string Encoding = "UTF-8", string Newline = "CRLF", bool Reconnect = true, int History = 5000,
    int PasteDelayMs = 0, string Echo = "", QuickCommand[]? Commands = null, HighlightRule[]? Highlights = null,
    SshEndpoint? Ssh = null, Guid Id = default)
{
    private static readonly SerialSettings DefaultSerialSettings = new();

    public SerialSettings Settings => Serial ?? DefaultSerialSettings;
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
