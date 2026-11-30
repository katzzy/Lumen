using System.Text;

namespace Lumen.Core;

public static class TerminalEncoding
{
    private const string Utf8 = "UTF-8";
    private const string Gb18030 = "GB18030";
    public static IReadOnlyList<string> SupportedNames { get; } = Array.AsReadOnly<string>([Utf8, Gb18030]);

    static TerminalEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static Encoding Get(string name) => name switch
    {
        Utf8 => new UTF8Encoding(false),
        Gb18030 => Encoding.GetEncoding(54936),
        _ => throw new ArgumentException("Invalid terminal encoding.")
    };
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
