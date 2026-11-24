namespace Lumen.Models;

using System.Text.Json.Serialization;

public sealed class AppSettings
{
    public const int MinFontSize = 8;
    public const int MaxFontSize = 40;
    public const int DefaultFontSize = 14;
    public const int MinScrollbackLines = 1000;
    public const int MaxScrollbackLines = 100000;
    public const int DefaultScrollbackLines = 10000;
    public const int MaxPasteDelayMs = 5000;
    /// <summary>Default terminal font; the settings dialog and the view use this value too.</summary>
    public const string DefaultFontFamily = "Cascadia Mono";

    /// <summary>Version of the on-disk shape these settings were written with.</summary>
    public int SchemaVersion { get; set; } = Services.JsonDefaults.CurrentSchemaVersion;

    public double FontSize { get; set; } = 14;
    public string FontFamily { get; set; } = DefaultFontFamily;
    public int ScrollbackLines { get; set; } = DefaultScrollbackLines;
    public string LogRoot { get; set; } = "";
    public bool AutoLog { get; set; } = true;
    public bool LogTimestamps { get; set; }
    public bool RawLog { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool ConfirmDangerousPaste { get; set; } = true;
    public int DefaultPasteDelayMs { get; set; } = 100;

    /// <summary>
    /// Repairs hand-edited settings.json: JSON may contain nulls and out-of-range
    /// numbers even though the C# properties are non-nullable.
    /// </summary>
    public void Normalize()
    {
        if (SchemaVersion <= 0) SchemaVersion = Services.JsonDefaults.CurrentSchemaVersion;
        FontSize = Math.Clamp(FontSize <= 0 ? DefaultFontSize : FontSize, MinFontSize, MaxFontSize);
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? DefaultFontFamily : FontFamily;
        ScrollbackLines = Math.Clamp(
            ScrollbackLines <= 0 ? DefaultScrollbackLines : ScrollbackLines,
            MinScrollbackLines,
            MaxScrollbackLines);
        LogRoot ??= "";
        DefaultPasteDelayMs = Math.Clamp(DefaultPasteDelayMs, 0, MaxPasteDelayMs);
    }

    [JsonIgnore]
    public string EffectiveLogRoot => string.IsNullOrWhiteSpace(LogRoot)
        ? Services.AppPaths.DefaultLogRoot
        : LogRoot;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
