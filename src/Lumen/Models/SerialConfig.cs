namespace Lumen.Models;

using System.Text.Json.Serialization;

public enum SerialParity
{
    None = 0,
    Odd = 1,
    Even = 2,
    Mark = 3,
    Space = 4
}

public enum SerialStopBits
{
    One = 0,
    OnePointFive = 1,
    Two = 2
}

public enum SerialFlowControl
{
    None = 0,
    RtsCts = 1,
    XonXoff = 2
}

public sealed class SerialConfig
{
    public const int MinBaudRate = 300;
    public const int MaxBaudRate = 4_000_000;
    public const int DefaultBaudRate = 9600;
    public const int MinBreakDurationMs = 10;
    public const int MaxBreakDurationMs = 5000;
    public const int MinDataBits = 5;
    public const int MaxDataBits = 8;

    public string PortName { get; set; } = "COM1";
    public int BaudRate { get; set; } = DefaultBaudRate;
    public int DataBits { get; set; } = 8;
    public SerialParity Parity { get; set; } = SerialParity.None;
    public SerialStopBits StopBits { get; set; } = SerialStopBits.One;
    public SerialFlowControl FlowControl { get; set; } = SerialFlowControl.None;
    public bool Dtr { get; set; } = true;
    public bool Rts { get; set; } = true;

    /// <summary>Duration of the BREAK signal pulse, in milliseconds.</summary>
    public int BreakDurationMs { get; set; } = 250;

    public SerialConfig Clone() => (SerialConfig)MemberwiseClone();

    /// <summary>Break duration clamped to the range accepted by the UI.</summary>
    [JsonIgnore]
    public int EffectiveBreakDurationMs => Math.Clamp(BreakDurationMs, MinBreakDurationMs, MaxBreakDurationMs);

    [JsonIgnore]
    public string Summary => $"{PortName} · {BaudRate} · {DataBits}{ParityLetter}{StopBitsLetter}";

    /// <summary>
    /// True when the name is something the transport can try to open: a COM port
    /// (optionally with the <c>\\.\</c> prefix) or a plain virtual/demo name. A
    /// name that could be a file system path is never accepted.
    /// </summary>
    public static bool IsValidPortName(string? name)
    {
        var value = (name ?? "").Trim();
        if (value.Length == 0 || value.Length > 64) return false;
        if (value is "." or "..") return false;
        if (value.StartsWith(@"\\.\", StringComparison.Ordinal)) value = value[4..];
        if (value.Length == 0) return false;

        if (value.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            var digits = value[3..];
            if (digits.Length > 0 && digits.All(char.IsAsciiDigit)) return true;
        }

        foreach (var ch in value)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '_' && ch != '-' && ch != '.') return false;
        }
        return true;
    }

    /// <summary>
    /// 5..8 data bits. Normalize clamps hand-edited files, but the transport refuses
    /// to open with a value it would otherwise have to guess (the DCB takes a byte
    /// and Windows silently ignores 0 or 9).
    /// </summary>
    public static bool IsValidDataBits(int bits) => bits is >= MinDataBits and <= MaxDataBits;

    private string ParityLetter => Parity switch
    {
        SerialParity.Odd => "O",
        SerialParity.Even => "E",
        SerialParity.Mark => "M",
        SerialParity.Space => "S",
        _ => "N"
    };

    private string StopBitsLetter => StopBits switch
    {
        SerialStopBits.Two => "2",
        SerialStopBits.OnePointFive => "1.5",
        _ => "1"
    };
}
