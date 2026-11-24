namespace Lumen.Models;

using System.Text.Json.Serialization;
using Lumen.Terminal;

public enum SessionTransportKind
{
    Serial = 0,
    NamedPipe = 1
}

public sealed class QuickCommand
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public bool Confirm { get; set; }

    public QuickCommand Clone() => new() { Name = Name, Command = Command, Confirm = Confirm };
}

public sealed class SessionProfile
{
    // Range limits used by Normalize; the editor offers the same numbers.
    private const int MaxPasteCharDelayMs = 1000;
    private const int MinEchoTimeoutMs = 200;
    private const int MaxEchoTimeoutMs = 60000;
    private const int MaxCooldownMs = 60000;

    /// <summary>Version of the on-disk shape this profile was written with.</summary>
    public int SchemaVersion { get; set; } = Services.JsonDefaults.CurrentSchemaVersion;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新会话";
    public string Group { get; set; } = "默认分组";
    public string VendorId { get; set; } = "auto";
    public SessionTransportKind TransportKind { get; set; } = SessionTransportKind.Serial;
    public string PipeName { get; set; } = "";
    public SerialConfig Serial { get; set; } = new();
    public string Encoding { get; set; } = "utf-8";
    public double FontSize { get; set; } = 14;
    /// <summary>0 = fit the window, otherwise 80 or 132 fixed columns.</summary>
    public int TerminalColumns { get; set; }
    public bool AutoLog { get; set; } = true;
    public bool AutoPaging { get; set; } = true;
    public string? LogDirectory { get; set; }
    public int PasteLineDelayMs { get; set; } = 100;
    public int SendCharDelayMs { get; set; }
    public bool WaitForEcho { get; set; }
    public int EchoTimeoutMs { get; set; } = 3000;
    public bool RawLog { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public string InitCommands { get; set; } = "";
    public bool ConfirmDangerousPaste { get; set; } = true;
    public List<QuickCommand> QuickCommands { get; set; } = new();
    public string Script { get; set; } = "";
    public bool ScriptAutoRun { get; set; }
    public List<ExpectRule> ExpectRules { get; set; } = new();
    public List<HighlightRule> HighlightRules { get; set; } = new();

    public static SessionProfile CreateDefault(string name = "新会话", string group = "默认分组") => new()
    {
        Name = name,
        Group = group
    };

    /// <summary>
    /// Independent copy of this profile. Built from the explicit field list in
    /// <see cref="ApplyFrom"/> instead of MemberwiseClone, so a newly added
    /// reference property cannot be silently shared between the original and the
    /// clone (and the clone cannot differ from the source through Normalize).
    /// </summary>
    public SessionProfile Clone()
    {
        var clone = new SessionProfile();
        clone.ApplyFrom(this);
        return clone;
    }

    /// <summary>
    /// Copies every persisted field from <paramref name="source"/> into this
    /// instance without changing its identity. Tabs and the session list keep
    /// sharing one profile object, so an edit must not replace it.
    /// </summary>
    public void ApplyFrom(SessionProfile source)
    {
        ArgumentNullException.ThrowIfNull(source);

        Id = source.Id;
        Name = source.Name;
        Group = source.Group;
        VendorId = source.VendorId;
        TransportKind = source.TransportKind;
        PipeName = source.PipeName;
        Serial = source.Serial?.Clone() ?? new SerialConfig();
        Encoding = source.Encoding;
        FontSize = source.FontSize;
        TerminalColumns = source.TerminalColumns;
        AutoLog = source.AutoLog;
        AutoPaging = source.AutoPaging;
        LogDirectory = source.LogDirectory;
        PasteLineDelayMs = source.PasteLineDelayMs;
        SendCharDelayMs = source.SendCharDelayMs;
        WaitForEcho = source.WaitForEcho;
        EchoTimeoutMs = source.EchoTimeoutMs;
        RawLog = source.RawLog;
        AutoReconnect = source.AutoReconnect;
        InitCommands = source.InitCommands;
        ConfirmDangerousPaste = source.ConfirmDangerousPaste;
        QuickCommands = (source.QuickCommands ?? new())
            .Where(q => q is not null).Select(q => q.Clone()).ToList();
        Script = source.Script;
        ScriptAutoRun = source.ScriptAutoRun;
        ExpectRules = (source.ExpectRules ?? new())
            .Where(r => r is not null).Select(r => r.Clone()).ToList();
        HighlightRules = (source.HighlightRules ?? new())
            .Where(r => r is not null).Select(r => r.Clone()).ToList();
        Normalize();
    }

    /// <summary>
    /// Repairs profiles that came from older or hand-edited session JSON.
    /// JSON can legally contain nulls even though the C# properties are
    /// non-nullable, and the UI assumes the collections are populated.
    /// </summary>
    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString("N");
        // Files without the field predate schema v2 (numeric enums, no field).
        if (SchemaVersion <= 0) SchemaVersion = Services.JsonDefaults.CurrentSchemaVersion;
        if (string.IsNullOrWhiteSpace(Name)) Name = "未命名会话";
        if (string.IsNullOrWhiteSpace(Group)) Group = "默认分组";
        if (string.IsNullOrWhiteSpace(VendorId)) VendorId = "auto";
        PipeName ??= "";
        // An unknown encoding name would otherwise reach Encoding.GetEncoding and throw.
        var encodingName = (Encoding ?? "").Trim();
        Encoding = encodingName.Length > 0 && EncodingUtil.TryResolve(encodingName, out _)
            ? encodingName
            : "utf-8";
        InitCommands ??= "";
        Script ??= "";

        if (!Enum.IsDefined(TransportKind)) TransportKind = SessionTransportKind.Serial;

        Serial ??= new SerialConfig();
        Serial.PortName = SerialConfig.IsValidPortName(Serial.PortName) ? Serial.PortName.Trim() : "COM1";
        // USB-UART bridges commonly run at 1.5M/3M, so only reject what the
        // transport cannot drive rather than clamping everything above 921600.
        if (Serial.BaudRate is < SerialConfig.MinBaudRate or > SerialConfig.MaxBaudRate)
        {
            Serial.BaudRate = SerialConfig.DefaultBaudRate;
        }
        Serial.DataBits = Math.Clamp(Serial.DataBits, SerialConfig.MinDataBits, SerialConfig.MaxDataBits);
        Serial.BreakDurationMs = Math.Clamp(
            Serial.BreakDurationMs,
            SerialConfig.MinBreakDurationMs,
            SerialConfig.MaxBreakDurationMs);
        // Enums are persisted as numbers, so a hand-edited file can carry a value
        // that would otherwise reach the Win32 layer.
        if (!Enum.IsDefined(Serial.Parity)) Serial.Parity = SerialParity.None;
        if (!Enum.IsDefined(Serial.StopBits)) Serial.StopBits = SerialStopBits.One;
        if (!Enum.IsDefined(Serial.FlowControl)) Serial.FlowControl = SerialFlowControl.None;

        FontSize = Math.Clamp(
            FontSize <= 0 ? AppSettings.DefaultFontSize : FontSize,
            AppSettings.MinFontSize,
            AppSettings.MaxFontSize);
        TerminalColumns = TerminalColumns is 80 or 132 ? TerminalColumns : 0;
        PasteLineDelayMs = Math.Clamp(PasteLineDelayMs, 0, AppSettings.MaxPasteDelayMs);
        SendCharDelayMs = Math.Clamp(SendCharDelayMs, 0, MaxPasteCharDelayMs);
        EchoTimeoutMs = Math.Clamp(EchoTimeoutMs, MinEchoTimeoutMs, MaxEchoTimeoutMs);

        QuickCommands ??= new();
        QuickCommands.RemoveAll(q => q is null);
        foreach (var command in QuickCommands)
        {
            command.Name ??= "";
            command.Command ??= "";
        }

        ExpectRules ??= new();
        ExpectRules.RemoveAll(r => r is null);
        foreach (var rule in ExpectRules)
        {
            rule.Pattern ??= "";
            rule.Response ??= "";
            rule.CooldownMs = Math.Clamp(rule.CooldownMs, 0, MaxCooldownMs);
            // An imported file may carry a pattern the runtime cannot compile; a
            // rule that never fires is worse than a visibly disabled one.
            if (rule.Enabled && rule.IsRegex && rule.Pattern.Length > 0 &&
                !RegexFactory.TryCompile(rule.Pattern, out _, out _))
            {
                rule.Enabled = false;
            }
        }

        HighlightRules ??= new();
        HighlightRules.RemoveAll(r => r is null);
        foreach (var rule in HighlightRules)
        {
            rule.Pattern ??= "";
            if (!ColorText.IsHexColor(rule.Color)) rule.Color = "#F0B429";
            if (rule.Enabled && rule.IsRegex && rule.Pattern.Length > 0 &&
                !RegexFactory.TryCompile(rule.Pattern, out _, out _))
            {
                rule.Enabled = false;
            }
        }
    }

    [JsonIgnore]
    public string DisplayPort => TransportKind == SessionTransportKind.NamedPipe
        ? PipeName
        : Serial?.PortName ?? "";

    [JsonIgnore]
    public string DisplaySummary => TransportKind == SessionTransportKind.NamedPipe
        ? $"管道 · {PipeName}"
        : Serial is null ? "" : $"{Serial.PortName} · {Serial.BaudRate}";
}
