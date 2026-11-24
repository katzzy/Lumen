using System.IO;
using System.Text.Json;
using System.Windows;
using Lumen.Controls;
using Lumen.Models;
using Lumen.Serial;
using Lumen.Terminal;
using Lumen.Services;
using Xunit;

namespace Lumen.Tests;

/// <summary>Model normalisation, JSON shaping, persistence and small UI helpers.</summary>
public sealed class ModelAndJsonTests
{
    [Fact]
    public void SerialConfig_Break_Duration_Defaults_And_Clamps()
    {
        var serialConfig = new SerialConfig();
        Assert.True(serialConfig.EffectiveBreakDurationMs == 250,
            $"break default: {serialConfig.EffectiveBreakDurationMs}");
        serialConfig.BreakDurationMs = 9999;
        Assert.True(serialConfig.EffectiveBreakDurationMs == 5000,
            $"break clamp high: {serialConfig.EffectiveBreakDurationMs}");
        serialConfig.BreakDurationMs = 1;
        Assert.True(serialConfig.EffectiveBreakDurationMs == 10,
            $"break clamp low: {serialConfig.EffectiveBreakDurationMs}");
    }

    [Fact]
    public void SessionProfile_Normalize_Keeps_Valid_Baud_Rates()
    {
        var highBaud = SessionProfile.CreateDefault();
        highBaud.Serial.BaudRate = 1500000;
        highBaud.Normalize();
        Assert.True(highBaud.Serial.BaudRate == 1500000,
            $"profile keeps high baud rate: {highBaud.Serial.BaudRate}");

        var lowBaud = SessionProfile.CreateDefault();
        lowBaud.Serial.BaudRate = 0;
        lowBaud.Normalize();
        Assert.True(lowBaud.Serial.BaudRate == SerialConfig.DefaultBaudRate,
            $"profile resets invalid baud rate: {lowBaud.Serial.BaudRate}");
    }

    [Fact]
    public void SessionProfile_Normalize_Rejects_Undefined_Enums_And_Port_Names()
    {
        var badEnums = SessionProfile.CreateDefault();
        badEnums.TransportKind = (SessionTransportKind)7;
        badEnums.Serial.Parity = (SerialParity)9;
        badEnums.Serial.StopBits = (SerialStopBits)5;
        badEnums.Serial.FlowControl = (SerialFlowControl)3;
        badEnums.Serial.PortName = @"..\evil";
        badEnums.Normalize();
        Assert.True(badEnums.TransportKind == SessionTransportKind.Serial &&
            badEnums.Serial.Parity == SerialParity.None &&
            badEnums.Serial.StopBits == SerialStopBits.One &&
            badEnums.Serial.FlowControl == SerialFlowControl.None,
            $"profile rejects undefined enums: {badEnums.TransportKind}/{badEnums.Serial.Parity}/" +
            $"{badEnums.Serial.StopBits}/{badEnums.Serial.FlowControl}");
        Assert.True(badEnums.Serial.PortName == "COM1",
            $"profile rejects bad port name: {badEnums.Serial.PortName}");
    }

    [Fact]
    public void EncodingUtil_Resolves_Known_Code_Pages()
    {
        Assert.True(EncodingUtil.Resolve("gb18030").CodePage == 54936,
            $"gb18030 uses its own code page: {EncodingUtil.Resolve("gb18030").CodePage}");
        Assert.True(EncodingUtil.Resolve("gbk").CodePage == 936,
            $"gbk resolves to 936: {EncodingUtil.Resolve("gbk").CodePage}");
        Assert.True(!EncodingUtil.TryResolve("klingon", out _), "unknown encoding rejected");
    }

    [Fact]
    public void SessionProfile_Normalize_Rejects_Unknown_Encoding()
    {
        var badEncoding = SessionProfile.CreateDefault();
        badEncoding.Encoding = "klingon";
        badEncoding.Normalize();
        Assert.True(badEncoding.Encoding == "utf-8", $"profile rejects unknown encoding: {badEncoding.Encoding}");
    }

    [Fact]
    public void JsonSerializer_Uses_Names_And_Schema_Version()
    {
        var shapeProfile = SessionProfile.CreateDefault("json shape");
        shapeProfile.TransportKind = SessionTransportKind.NamedPipe;
        shapeProfile.Serial.StopBits = SerialStopBits.OnePointFive;
        string shapeJson = JsonSerializer.Serialize(shapeProfile, JsonDefaults.Store);
        Assert.True(shapeJson.Contains("\"transportKind\": \"namedPipe\"", StringComparison.Ordinal) &&
            shapeJson.Contains("\"stopBits\": \"onePointFive\"", StringComparison.Ordinal) &&
            shapeJson.Contains("\"schemaVersion\": 2", StringComparison.Ordinal),
            $"enums and schema are serialized by name: {shapeJson.Split('\n').FirstOrDefault() ?? ""}");

        const string legacyJson =
            "{\"id\":\"legacy-1\",\"name\":\"legacy\",\"transportKind\":1," +
            "\"serial\":{\"portName\":\"COM3\",\"baudRate\":9600,\"stopBits\":1}}";
        var legacyProfile = JsonSerializer.Deserialize<SessionProfile>(legacyJson, JsonDefaults.Store)!;
        legacyProfile.Normalize();
        Assert.True(legacyProfile.TransportKind == SessionTransportKind.NamedPipe &&
            legacyProfile.Serial.StopBits == SerialStopBits.OnePointFive &&
            legacyProfile.SchemaVersion == JsonDefaults.CurrentSchemaVersion,
            $"legacy numeric enums still load: {legacyProfile.TransportKind}/" +
            $"{legacyProfile.Serial.StopBits}/{legacyProfile.SchemaVersion}");
    }

    [Fact]
    public void SessionStore_Quarantines_Corrupt_File_And_Recovers()
    {
        using var dir = new TempDirectory("lumen-store");

        string sessionsPath = dir.File("sessions.json");
        File.WriteAllText(sessionsPath, "{ this is not json");
        var store = new SessionStore(sessionsPath);
        store.Load();
        Assert.True(store.Sessions.Count == 0 &&
            !File.Exists(sessionsPath) &&
            Directory.GetFiles(dir.FullPath, "sessions.json.bad-*").Length == 1 &&
            store.LoadWarning is not null,
            $"session load quarantines corrupt file: {store.LoadWarning ?? "no warning"}");

        store.Add(SessionProfile.CreateDefault("after-corrupt"));
        var reloaded = new SessionStore(sessionsPath);
        reloaded.Load();
        Assert.True(reloaded.Sessions.Count == 1 && reloaded.Sessions[0].Name == "after-corrupt",
            $"session save after recovery: {reloaded.Sessions.Count}");
    }

    [Fact]
    public void SettingsService_Normalizes_And_Quarantines_Bad_File()
    {
        using var dir = new TempDirectory("lumen-settings");

        string settingsPath = dir.File("settings.json");
        File.WriteAllText(settingsPath,
            "{\"fontFamily\": null, \"fontSize\": 0, \"scrollbackLines\": -5, \"defaultPasteDelayMs\": -20}");
        var settings = SettingsService.LoadFrom(settingsPath);
        Assert.True(settings.FontFamily == AppSettings.DefaultFontFamily,
            $"settings default font family: {settings.FontFamily}");
        Assert.True(settings.FontSize >= AppSettings.MinFontSize &&
            settings.ScrollbackLines >= AppSettings.MinScrollbackLines &&
            settings.DefaultPasteDelayMs == 0,
            $"settings normalize on load: {settings.FontSize}/{settings.ScrollbackLines}/" +
            $"{settings.DefaultPasteDelayMs}");
        Assert.True(SettingsService.LoadWarning is null,
            $"settings valid file has no warning: {SettingsService.LoadWarning ?? ""}");

        File.WriteAllText(settingsPath, "][");
        var fallback = SettingsService.LoadFrom(settingsPath);
        Assert.True(fallback.FontSize == 14 &&
            Directory.GetFiles(dir.FullPath, "settings.json.bad-*").Length == 1 &&
            SettingsService.LoadWarning is not null,
            $"settings quarantine corrupt file: {SettingsService.LoadWarning ?? "no warning"}");
    }

    [Fact]
    public void SessionProfile_Normalize_Repairs_Explicit_Nulls()
    {
        var malformed = new SessionProfile
        {
            Id = "",
            Name = "",
            Group = "",
            VendorId = "",
            Serial = null!,
            QuickCommands = null!,
            ExpectRules = null!,
            HighlightRules = null!
        };
        malformed.Normalize();
        Assert.True(malformed.Serial is not null &&
            malformed.QuickCommands is not null &&
            malformed.ExpectRules is not null &&
            malformed.HighlightRules is not null,
            "profile normalize repairs null collections");
        Assert.True(malformed.Id.Length > 0 && malformed.Name.Length > 0,
            $"profile normalize fills identity: id={malformed.Id} name={malformed.Name}");
    }

    [Fact]
    public void SessionProfile_Clone_Is_Null_Safe()
    {
        var clonedMalformed = new SessionProfile
        {
            Serial = null!,
            QuickCommands = null!,
            ExpectRules = null!,
            HighlightRules = null!
        }.Clone();
        Assert.True(clonedMalformed.Serial is not null &&
            clonedMalformed.QuickCommands is not null &&
            clonedMalformed.ExpectRules is not null &&
            clonedMalformed.HighlightRules is not null,
            "profile clone is null safe");
    }

    [Fact]
    public void SessionProfile_Clone_Is_Independent_And_Serializes_Identically()
    {
        var cloneSource = SessionProfile.CreateDefault("clone source", "clone group");
        cloneSource.TransportKind = SessionTransportKind.NamedPipe;
        cloneSource.PipeName = "com_9";
        cloneSource.Serial.BaudRate = 115200;
        cloneSource.Encoding = "gbk";
        cloneSource.Script = "log hi";
        cloneSource.ScriptAutoRun = true;
        cloneSource.QuickCommands.Add(new QuickCommand { Name = "a", Command = "show version", Confirm = true });
        cloneSource.ExpectRules.Add(new ExpectRule { Pattern = "ready", Response = "go", CooldownMs = 250 });
        cloneSource.HighlightRules.Add(new HighlightRule { Pattern = "ERROR", Color = "#F85149" });

        var cloneCopy = cloneSource.Clone();
        cloneCopy.QuickCommands[0].Name = "changed";
        cloneCopy.Serial.BaudRate = 9600;
        cloneCopy.ExpectRules[0].Response = "stop";

        Assert.True(cloneSource.QuickCommands[0].Name == "a" &&
            cloneSource.Serial.BaudRate == 115200 &&
            cloneSource.ExpectRules[0].Response == "go",
            $"clone is independent: {cloneSource.QuickCommands[0].Name}/" +
            $"{cloneSource.Serial.BaudRate}/{cloneSource.ExpectRules[0].Response}");

        string sourceJson = JsonSerializer.Serialize(cloneSource, JsonDefaults.Store);
        string cloneJson = JsonSerializer.Serialize(cloneSource.Clone(), JsonDefaults.Store);
        Assert.True(sourceJson == cloneJson, "clone serializes identically");
    }

    [Fact]
    public void VendorCatalog_QuickCommands_Are_Copies()
    {
        var vendor = VendorCatalog.Find("cisco");
        var first = vendor.QuickCommands.FirstOrDefault();
        Assert.True(first is not null, "vendor exposes quick commands");
        if (first is not null)
        {
            first.Name = "mutated";
            var again = VendorCatalog.Find("cisco").QuickCommands.First();
            Assert.True(again.Name != "mutated", $"vendor quick commands are copies: {again.Name}");
        }
    }

    [Fact]
    public void SerialPortInfo_Detects_Bluetooth_Adapters()
    {
        var bluetooth = new SerialPortInfo("COM5", "蓝牙链接上的标准串行", "Standard Serial over Bluetooth link");
        Assert.True(bluetooth.IsBluetooth && bluetooth.KindLabel == "BT", "bluetooth badge");
    }

    [Fact]
    public void ImeCandidatePositioner_Places_Candidate_Below_Caret()
    {
        var candidate = ImeCandidatePositioner.GetCandidatePoint(new Point(10, 20), 18);
        Assert.True(candidate == new Point(10, 38), $"ime candidate below caret: {candidate}");
    }
}
