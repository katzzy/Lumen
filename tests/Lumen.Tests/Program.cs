using Lumen.Models;
using Lumen.Serial;
using Lumen.Services;
using Lumen.Terminal;
using Lumen.Transfer;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;

int failures = 0;

void Check(string name, bool condition, string detail = "")
{
    if (condition)
    {
        Console.WriteLine($"OK   {name}");
    }
    else
    {
        failures++;
        Console.WriteLine($"FAIL {name} {detail}");
    }
}

static TerminalLine Line(string text, int width, bool wrapped = false)
{
    var line = new TerminalLine(width);
    for (int i = 0; i < text.Length && i < width; i++)
    {
        line.Cells[i] = new Cell { Rune = text[i] };
    }
    line.Wrapped = wrapped;
    return line;
}

// Builds an XMODEM/YMODEM frame (SOH/STX + seq + ~seq + data + CRC-16).
static byte[] TransferFrame(byte sequence, byte[] payload, bool oneK)
{
    int size = oneK ? 1024 : 128;
    var frame = new byte[3 + size + 2];
    frame[0] = oneK ? (byte)0x02 : (byte)0x01;
    frame[1] = sequence;
    frame[2] = (byte)(255 - sequence);
    Array.Copy(payload, 0, frame, 3, Math.Min(payload.Length, size));

    ushort crc = 0;
    for (int i = 3; i < 3 + size; i++)
    {
        crc ^= (ushort)(frame[i] << 8);
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
    }
    frame[^2] = (byte)(crc >> 8);
    frame[^1] = (byte)crc;
    return frame;
}

static int NextByte(LoopChannel channel, CancellationToken token) =>
    channel.ReadByteAsync(5000, token).GetAwaiter().GetResult();

/// <summary>
/// Temp directory that is actually writable: confined/container environments can
/// expose a %TEMP% the process may not write to.
/// </summary>
static string TempPath()
{
    string[] candidates =
    {
        Path.GetTempPath(),
        Path.Combine(AppContext.BaseDirectory, "tmp")
    };

    foreach (var candidate in candidates)
    {
        try
        {
            Directory.CreateDirectory(candidate);
            string probe = Path.Combine(candidate, "lumen-probe-" + Guid.NewGuid().ToString("N"));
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

// Reflow
var wrapped = new[]
{
    Line("abcdefghij", 10, wrapped: true),
    Line("klmnopqrst", 10)
};
var reflow = TerminalReflow.Reflow(wrapped, 4, 1, 2);
Check("reflow line count", reflow.Lines.Count == 5, $"count={reflow.Lines.Count}");
Check("reflow first line", reflow.Lines[0].GetText() == "abcd", reflow.Lines[0].GetText());
Check("reflow wrapped flags", reflow.Lines[0].Wrapped && !reflow.Lines[^1].Wrapped);
Check("reflow cursor", reflow.CursorLine == 3 && reflow.CursorColumn == 0,
    $"cursor={reflow.CursorLine},{reflow.CursorColumn}");

var wideLine = new TerminalLine(4);
wideLine.Cells[0] = new Cell { Rune = 'a' };
wideLine.Cells[1] = new Cell { Rune = 'a' };
wideLine.Cells[2] = new Cell { Rune = 'a' };
wideLine.Cells[3] = new Cell { Rune = '中', Flags = CellFlags.Wide };
var wide = TerminalReflow.Reflow(new[] { wideLine }, 4, 0, 3);
Check("wide glyph preserved", wide.Lines[0].GetText() == "aaa" && wide.Lines[1].GetText().StartsWith("中"),
    string.Join("|", wide.Lines.Select(l => l.GetText())));

var prompt = TerminalReflow.Reflow(new[] { Line("Switch#", 10) }, 5, 0, 7);
Check("prompt cursor after #", prompt.CursorLine == 1 && prompt.CursorColumn == 2,
    $"cursor={prompt.CursorLine},{prompt.CursorColumn}");
var boundary = TerminalReflow.Reflow(new[] { Line("abcde", 5) }, 5, 0, 5);
Check("boundary cursor on last cell", boundary.CursorLine == 0 && boundary.CursorColumn == 4,
    $"cursor={boundary.CursorLine},{boundary.CursorColumn}");

// Screen resizing
var buffer = new ScreenBuffer(10, 3);
buffer.PrintString("abcdefghij");
buffer.CarriageReturn();
buffer.LineFeed();
buffer.PrintString("klmno");
buffer.Resize(5, 3);
string text = string.Join("|", Enumerable.Range(0, buffer.TotalDisplayLines)
    .Select(i => buffer.GetDisplayLine(i)?.GetText() ?? ""));
Check("width resize preserves text",
    text.Contains("abcde") && text.Contains("fghij") && text.Contains("klmno"), text);

var heightBuffer = new ScreenBuffer(20, 5);
for (int i = 0; i < 4; i++)
{
    heightBuffer.PrintString($"line{i}");
    heightBuffer.CarriageReturn();
    heightBuffer.LineFeed();
}
heightBuffer.Resize(20, 2);
string heightText = string.Join("|", Enumerable.Range(0, heightBuffer.TotalDisplayLines)
    .Select(i => heightBuffer.GetDisplayLine(i)?.GetText() ?? ""));
Check("height resize preserves text",
    heightText.Contains("line0") && heightText.Contains("line3") && heightBuffer.Rows == 2, heightText);

var ringBuffer = new ScreenBuffer(40, 3) { ScrollbackLimit = 10 };
for (int i = 0; i < 25; i++)
{
    ringBuffer.PrintString($"ring{i:D2}");
    ringBuffer.CarriageReturn();
    ringBuffer.LineFeed();
}
Check("scrollback ring cap", ringBuffer.ScrollbackCount == 10 && ringBuffer.ScrollbackLimit == 10,
    $"count={ringBuffer.ScrollbackCount} cap={ringBuffer.ScrollbackLimit}");

var fullBuffer = new ScreenBuffer(100, 5);
for (int i = 0; i < 700; i++)
{
    fullBuffer.PrintString($"line {i:D4} " + new string('x', 30));
    fullBuffer.CarriageReturn();
    fullBuffer.LineFeed();
}
fullBuffer.Resize(60, 5);
Check("full reflow pending", fullBuffer.NeedsFullReflow);
fullBuffer.ReflowAll();
Check("full reflow rewraps", !fullBuffer.NeedsFullReflow &&
    Enumerable.Range(0, fullBuffer.TotalDisplayLines)
        .All(i => fullBuffer.GetDisplayLine(i)?.Cells.Length == 60));

// Text / unicode
var emojiLine = new TerminalLine(8);
emojiLine.Cells[0] = new Cell { Rune = 'A' };
emojiLine.Cells[1] = new Cell { Rune = 0x1F600, Flags = CellFlags.Wide };
emojiLine.Cells[2] = new Cell { Flags = CellFlags.WideTail };
emojiLine.Cells[3] = new Cell { Rune = 'B' };
Check("emoji text", emojiLine.GetText() == "A😀B", emojiLine.GetText());
var (emojiText, emojiMap) = emojiLine.GetTextWithCells();
Check("emoji text map", emojiText == "A😀B" && emojiMap.SequenceEqual(new[] { 0, 1, 1, 3 }),
    string.Join(",", emojiMap));

var cjkLine = new TerminalLine(4);
cjkLine.Cells[0] = new Cell { Rune = '中', Flags = CellFlags.Wide };
cjkLine.Cells[1] = new Cell { Flags = CellFlags.WideTail };
cjkLine.Cells[2] = new Cell { Rune = 'A' };
var (cjkText, cjkMap) = cjkLine.GetTextWithCells();
Check("cjk text map", cjkText == "中A" && cjkMap.SequenceEqual(new[] { 0, 2 }),
    string.Join(",", cjkMap));

var bluetooth = new SerialPortInfo("COM5", "蓝牙链接上的标准串行", "Standard Serial over Bluetooth link");
Check("bluetooth badge", bluetooth.IsBluetooth && bluetooth.KindLabel == "BT");

var candidate = Lumen.Controls.ImeCandidatePositioner.GetCandidatePoint(new Point(10, 20), 18);
Check("ime candidate below caret", candidate == new Point(10, 38), candidate.ToString());

string logPath = Path.Combine(Environment.CurrentDirectory, $"lumen-test-{Guid.NewGuid():N}.log");
try
{
    using var log = new LogService();
    log.Start(logPath, timestamp: false, Encoding.UTF8);
    log.Write("received line\r\n");
    log.Write("\x1b[31mansi red\x1b[0m\r\n");
    log.WriteTx("show version\r");
    log.Stop();
    string logText = File.ReadAllText(logPath);
    Check("tx log", logText.Contains("received line") && logText.Contains("[TX] show version"), logText);
    Check("ansi stripped", logText.Contains("ansi red") && !logText.Contains('\x1b'), logText);
}
finally
{
    if (File.Exists(logPath)) File.Delete(logPath);
}

// Arbitrary byte input
Check("hex bytes", ByteSequenceParser.TryParse("1B 5B 32 4A", ByteInputMode.Hex, Encoding.UTF8, out var hexBytes, out _)
    && hexBytes.SequenceEqual(new byte[] { 0x1B, 0x5B, 0x32, 0x4A }), string.Join(",", hexBytes));
Check("hex bytes continuous and prefixed",
    ByteSequenceParser.TryParse("0x1B5B", ByteInputMode.Hex, Encoding.UTF8, out var hexBytes2, out _)
    && hexBytes2.SequenceEqual(new byte[] { 0x1B, 0x5B }), string.Join(",", hexBytes2));
Check("escape bytes", ByteSequenceParser.TryParse("\\x1b[2J\\r\\n", ByteInputMode.Escape, Encoding.UTF8, out var escBytes, out _)
    && escBytes.SequenceEqual(new byte[] { 0x1B, 0x5B, 0x32, 0x4A, 0x0D, 0x0A }), string.Join(",", escBytes));
Check("control caret", ByteSequenceParser.TryParse("^C", ByteInputMode.Escape, Encoding.UTF8, out var ctrlBytes, out _)
    && ctrlBytes.SequenceEqual(new byte[] { 0x03 }), string.Join(",", ctrlBytes));
Check("unicode escape", ByteSequenceParser.TryParse("\\u4E2D", ByteInputMode.Escape, Encoding.UTF8, out var uBytes, out _)
    && uBytes.SequenceEqual(new byte[] { 0xE4, 0xB8, 0xAD }), string.Join(",", uBytes));
Check("bad escape rejected", !ByteSequenceParser.TryParse("\\q", ByteInputMode.Escape, Encoding.UTF8, out _, out _));
Check("escaped caret is literal",
    ByteSequenceParser.TryParse("\\^C x\\^y", ByteInputMode.Escape, Encoding.UTF8, out var caretBytes, out _) &&
    caretBytes.SequenceEqual(Encoding.ASCII.GetBytes("^C x^y")),
    string.Join(",", caretBytes));
Check("text mode", ByteSequenceParser.TryParse("AB", ByteInputMode.Text, Encoding.ASCII, out var textBytes, out _)
    && textBytes.SequenceEqual(new byte[] { 0x41, 0x42 }), string.Join(",", textBytes));

// Break duration configuration
var serialConfig = new SerialConfig();
Check("break default", serialConfig.EffectiveBreakDurationMs == 250, serialConfig.EffectiveBreakDurationMs.ToString());
serialConfig.BreakDurationMs = 9999;
Check("break clamp high", serialConfig.EffectiveBreakDurationMs == 5000, serialConfig.EffectiveBreakDurationMs.ToString());
serialConfig.BreakDurationMs = 1;
Check("break clamp low", serialConfig.EffectiveBreakDurationMs == 10, serialConfig.EffectiveBreakDurationMs.ToString());

// Profile normalization: high USB-UART baud rates and hand-edited values.
var highBaud = SessionProfile.CreateDefault();
highBaud.Serial.BaudRate = 1500000;
highBaud.Normalize();
Check("profile keeps high baud rate", highBaud.Serial.BaudRate == 1500000, highBaud.Serial.BaudRate.ToString());

var lowBaud = SessionProfile.CreateDefault();
lowBaud.Serial.BaudRate = 0;
lowBaud.Normalize();
Check("profile resets invalid baud rate", lowBaud.Serial.BaudRate == SerialConfig.DefaultBaudRate,
    lowBaud.Serial.BaudRate.ToString());

var badEnums = SessionProfile.CreateDefault();
badEnums.TransportKind = (SessionTransportKind)7;
badEnums.Serial.Parity = (SerialParity)9;
badEnums.Serial.StopBits = (SerialStopBits)5;
badEnums.Serial.FlowControl = (SerialFlowControl)3;
badEnums.Serial.PortName = @"..\evil";
badEnums.Normalize();
Check("profile rejects undefined enums",
    badEnums.TransportKind == SessionTransportKind.Serial &&
    badEnums.Serial.Parity == SerialParity.None &&
    badEnums.Serial.StopBits == SerialStopBits.One &&
    badEnums.Serial.FlowControl == SerialFlowControl.None,
    $"{badEnums.TransportKind}/{badEnums.Serial.Parity}/{badEnums.Serial.StopBits}/{badEnums.Serial.FlowControl}");
Check("profile rejects bad port name", badEnums.Serial.PortName == "COM1", badEnums.Serial.PortName);

Check("pipe normalize backslash prefix", NamedPipeTransport.NormalizePipeName(@"\\.\pipe\com_1") == "com_1");
Check("pipe normalize extended prefix", NamedPipeTransport.NormalizePipeName(@"\\?\pipe\com_3") == "com_3",
    NamedPipeTransport.NormalizePipeName(@"\\?\pipe\com_3"));
Check("pipe normalize scheme prefix", NamedPipeTransport.NormalizePipeName("pipe:com_2") == "com_2");

// A transport that was disposed or closed must not pretend the write succeeded.
{
    var disposedPipe = new NamedPipeTransport("lumen-test-disposed");
    disposedPipe.Dispose();
    bool pipeWriteThrew = false;
    try
    {
        disposedPipe.Write(new byte[] { 1 });
    }
    catch (Exception ex) when (ex is ObjectDisposedException or IOException)
    {
        pipeWriteThrew = true;
    }
    Check("disposed pipe write throws", pipeWriteThrew);

    bool pipeOpenThrew = false;
    try
    {
        disposedPipe.OpenAsync().GetAwaiter().GetResult();
    }
    catch (ObjectDisposedException)
    {
        pipeOpenThrew = true;
    }
    Check("disposed pipe open throws", pipeOpenThrew);

    var disposedDemo = new DemoTransport();
    disposedDemo.Dispose();
    bool demoWriteThrew = false;
    try
    {
        disposedDemo.Write(new byte[] { 0x41 });
    }
    catch (SerialException)
    {
        demoWriteThrew = true;
    }
    Check("disposed demo transport rejects writes", demoWriteThrew);

    bool demoOpenThrew = false;
    try
    {
        disposedDemo.OpenAsync().GetAwaiter().GetResult();
    }
    catch (ObjectDisposedException)
    {
        demoOpenThrew = true;
    }
    Check("disposed demo transport rejects open", demoOpenThrew);
}

Check("port enumeration does not throw", SerialPortEnumerator.GetPorts() is not null);

// A write on a closed serial port must report the loss instead of dropping bytes.
using (var closedSerial = new SerialConnection(new SerialConfig { PortName = "COM77" }))
{
    bool threw = false;
    try
    {
        closedSerial.Write(new byte[] { 0xA5 });
    }
    catch (SerialException)
    {
        threw = true;
    }
    Check("serial write on closed port throws", threw);
}

// Persistence: a corrupt JSON file is moved aside, never silently overwritten.
{
    string dir = Path.Combine(TempPath(), "lumen-store-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string sessionsPath = Path.Combine(dir, "sessions.json");
        File.WriteAllText(sessionsPath, "{ this is not json");
        var store = new SessionStore(sessionsPath);
        store.Load();
        Check("session load quarantines corrupt file",
            store.Sessions.Count == 0 &&
            !File.Exists(sessionsPath) &&
            Directory.GetFiles(dir, "sessions.json.bad-*").Length == 1 &&
            store.LoadWarning is not null,
            store.LoadWarning ?? "no warning");

        store.Add(SessionProfile.CreateDefault("after-corrupt"));
        var reloaded = new SessionStore(sessionsPath);
        reloaded.Load();
        Check("session save after recovery",
            reloaded.Sessions.Count == 1 && reloaded.Sessions[0].Name == "after-corrupt",
            reloaded.Sessions.Count.ToString());

        string settingsPath = Path.Combine(dir, "settings.json");
        File.WriteAllText(settingsPath,
            "{\"fontFamily\": null, \"fontSize\": 0, \"scrollbackLines\": -5, \"defaultPasteDelayMs\": -20}");
        var settings = SettingsService.LoadFrom(settingsPath);
        Check("settings normalize on load",
            settings.FontFamily == AppSettings.DefaultFontFamily &&
            settings.FontSize >= AppSettings.MinFontSize &&
            settings.ScrollbackLines >= AppSettings.MinScrollbackLines &&
            settings.DefaultPasteDelayMs == 0,
            $"{settings.FontFamily}/{settings.FontSize}/{settings.ScrollbackLines}/{settings.DefaultPasteDelayMs}");
        Check("settings valid file has no warning", SettingsService.LoadWarning is null,
            SettingsService.LoadWarning ?? "");

        File.WriteAllText(settingsPath, "][");
        var fallback = SettingsService.LoadFrom(settingsPath);
        Check("settings quarantine corrupt file",
            fallback.FontSize == 14 &&
            Directory.GetFiles(dir, "settings.json.bad-*").Length == 1 &&
            SettingsService.LoadWarning is not null,
            SettingsService.LoadWarning ?? "no warning");
    }
    finally
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch
        {
            // best effort
        }
    }
}

// Logging: a stopped worker must not close the writer of the next session.
{
    string restartLogPath = Path.Combine(TempPath(), $"lumen-log-{Guid.NewGuid():N}.log");
    try
    {
        using var restarted = new LogService();
        restarted.Start(restartLogPath, timestamp: false, Encoding.UTF8);
        restarted.Write("first session\n");
        restarted.Stop();
        restarted.Start(restartLogPath, timestamp: false, Encoding.UTF8);
        restarted.Write("second session\n");
        Check("log service restarts", restarted.IsActive);
        restarted.Stop();
        string restartText = File.ReadAllText(restartLogPath);
        Check("log restart keeps writing", restartText.Contains("second session"), restartText);
    }
    finally
    {
        if (File.Exists(restartLogPath)) File.Delete(restartLogPath);
    }
}

// Hex buffer
var hexBuffer = new HexBuffer(1024);
var payload = new byte[1200];
for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);
hexBuffer.Append(payload);
Check("hex buffer total", hexBuffer.TotalBytes == 1200, hexBuffer.TotalBytes.ToString());
Check("hex buffer cap", hexBuffer.Count <= 1024 && hexBuffer.Count % HexBuffer.BytesPerLine == 0,
    $"count={hexBuffer.Count}");
var firstLine = new byte[HexBuffer.BytesPerLine];
int copied = hexBuffer.CopyLine(0, firstLine);
Check("hex buffer trimmed offset", copied == 16 && firstLine[0] == payload[(int)hexBuffer.BaseOffset],
    $"copied={copied} first={firstLine[0]} base={hexBuffer.BaseOffset}");
Check("hex buffer line offsets", hexBuffer.LineOffset(1) - hexBuffer.LineOffset(0) == HexBuffer.BytesPerLine);

// The hex buffer is a ring: many small appends and one oversized chunk must both
// keep exactly the newest capacity bytes, in order.
{
    var ring = new HexBuffer(1024);
    var stream = new byte[5000];
    for (int i = 0; i < stream.Length; i++) stream[i] = (byte)(i % 251);
    for (int offset = 0; offset < stream.Length; offset += 7)
    {
        int count = Math.Min(7, stream.Length - offset);
        ring.Append(stream.AsSpan(offset, count));
    }
    byte[] stored = ring.ToArray();
    Check("hex ring keeps newest bytes",
        ring.TotalBytes == stream.Length &&
        ring.BaseOffset + ring.Count == ring.TotalBytes &&
        ring.Count <= 1024 &&
        stored.SequenceEqual(stream[^stored.Length..]),
        $"total={ring.TotalBytes} base={ring.BaseOffset} count={ring.Count}");

    var oversized = new byte[5000];
    for (int i = 0; i < oversized.Length; i++) oversized[i] = (byte)(i % 241);
    var chunkRing = new HexBuffer(1024);
    chunkRing.Append(oversized);
    byte[] chunkStored = chunkRing.ToArray();
    Check("hex ring keeps the tail of a huge chunk",
        chunkStored.Length == 1024 &&
        chunkStored.SequenceEqual(oversized[^1024..]) &&
        chunkRing.BaseOffset == oversized.Length - 1024,
        $"count={chunkStored.Length} base={chunkRing.BaseOffset}");

    var lineBytes = new byte[HexBuffer.BytesPerLine];
    int copiedLine = ring.CopyLine(1, lineBytes);
    Check("hex ring line copy matches the stream",
        copiedLine == HexBuffer.BytesPerLine &&
        lineBytes[0] == stream[(int)(ring.BaseOffset + HexBuffer.BytesPerLine)],
        $"copied={copiedLine} first={lineBytes[0]} base={ring.BaseOffset}");
    Check("hex ring ignores lines past the end",
        ring.CopyLine(ring.LineCount + 2, lineBytes) == 0);
}

// Raw log preserves escapes and control characters
string rawLogPath = Path.Combine(Environment.CurrentDirectory, $"lumen-raw-{Guid.NewGuid():N}.log");
try
{
    using var rawLog = new LogService();
    rawLog.Start(rawLogPath, timestamp: false, Encoding.UTF8, raw: true);
    Check("raw log active", rawLog.RawEnabled);
    rawLog.Write("\x1b[31mraw red\x1b[0m\r\n");
    rawLog.Stop();
    string rawText = File.ReadAllText(rawLogPath);
    Check("raw log keeps ansi", rawText.Contains('\x1b') && rawText.Contains("raw red"), rawText);
    Check("raw log keeps crlf", rawText.Contains("\r\n"), rawText.Replace("\r", "<CR>").Replace("\n", "<LF>"));
}
finally
{
    if (File.Exists(rawLogPath)) File.Delete(rawLogPath);
}

// XMODEM / XMODEM-1K / YMODEM loopback round trips
void TransferRoundTrip(TransferProtocol protocol, int size, string name)
{
    string source = Path.Combine(Environment.CurrentDirectory, $"lumen-send-{Guid.NewGuid():N}.bin");
    string target = Path.Combine(Environment.CurrentDirectory, $"lumen-recv-{Guid.NewGuid():N}.bin");
    try
    {
        var data = new byte[size];
        new Random(1234567 + size).NextBytes(data);
        File.WriteAllBytes(source, data);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var send = FileTransferEngine.RunAsync(
            new TransferOptions(protocol, TransferDirection.Send, source), sender, null, cts.Token);
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(protocol, TransferDirection.Receive, target), receiver, null, cts.Token);
        Task.WhenAll(send, receive).GetAwaiter().GetResult();
        bool equal = File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(data);
        Check($"{name} round trip", equal,
            equal ? "" : $"expected={size} actual={(File.Exists(target) ? new FileInfo(target).Length : -1)}");
    }
    catch (Exception ex)
    {
        Check($"{name} round trip", false, ex.Message);
    }
    finally
    {
        if (File.Exists(source)) File.Delete(source);
        if (File.Exists(target)) File.Delete(target);
    }
}

TransferRoundTrip(TransferProtocol.Xmodem, 512, "xmodem");
TransferRoundTrip(TransferProtocol.Xmodem, 300, "xmodem padded");
TransferRoundTrip(TransferProtocol.Xmodem1K, 2048, "xmodem-1k");
TransferRoundTrip(TransferProtocol.XmodemChecksum, 512, "xmodem-checksum");
TransferRoundTrip(TransferProtocol.Ymodem, 2500, "ymodem");

// YMODEM header parsing: real senders write "name\0size mtime mode ..." (lrzsz `sz`).
{
    var header = new byte[128];
    var name = Encoding.ASCII.GetBytes("firmware.bin");
    Array.Copy(name, header, name.Length);
    var sizeField = Encoding.ASCII.GetBytes("4096 1700000000 100644 0 0 ");
    Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
    FileTransferEngine.ParseYmodemHeader(header, out var parsedName, out var parsedSize);
    Check("ymodem header parses sz size field",
        parsedSize == 4096 && parsedName == "firmware.bin", $"{parsedName}/{parsedSize}");
}

Check("ymodem header name strips directories",
    FileTransferEngine.SanitizeReceivedName(@"..\..\windows\evil.exe") == "evil.exe",
    FileTransferEngine.SanitizeReceivedName(@"..\..\windows\evil.exe"));
Check("ymodem header name rejects traversal",
    FileTransferEngine.SanitizeReceivedName("..") == "received.bin");
Check("ymodem header name rejects invalid characters",
    FileTransferEngine.SanitizeReceivedName("a<b>.bin") == "received.bin");
Check("ymodem header name falls back when empty",
    FileTransferEngine.SanitizeReceivedName("") == "received.bin");

// A drain must leave the line empty so a NAK cannot answer a stale byte.
{
    var drainA = new LoopChannel();
    var drainB = new LoopChannel();
    drainA.Connect(drainB);
    drainB.Connect(drainA);
    drainB.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None).GetAwaiter().GetResult();
    FileTransferEngine.DrainInputAsync(drainA, CancellationToken.None).GetAwaiter().GetResult();
    Check("transfer drain consumes stale bytes",
        drainA.ReadByteAsync(20, CancellationToken.None).GetAwaiter().GetResult() == -1);
}

// Receives a single file from a hand-written sz-style peer, into a directory target.
{
    string dir = Path.Combine(TempPath(), "lumen-ymodem-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var szPayload = new byte[300];
        for (int i = 0; i < szPayload.Length; i++) szPayload[i] = (byte)(i * 7 % 251);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, dir),
            receiver, null, cts.Token);

        bool ok = true;
        string detail = "";
        try
        {
            ok &= NextByte(sender, cts.Token) == 0x43; // 'C'

            var header = new byte[128];
            var name = Encoding.ASCII.GetBytes("szfile.bin");
            Array.Copy(name, header, name.Length);
            var sizeField = Encoding.ASCII.GetBytes($"{szPayload.Length} 1700000000 100644 0 0 ");
            Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
            sender.WriteAsync(TransferFrame(0, header, oneK: false), cts.Token).GetAwaiter().GetResult();
            ok &= NextByte(sender, cts.Token) == 0x06; // ACK header
            ok &= NextByte(sender, cts.Token) == 0x43; // 'C' for the data block

            sender.WriteAsync(TransferFrame(1, szPayload, oneK: true), cts.Token).GetAwaiter().GetResult();
            ok &= NextByte(sender, cts.Token) == 0x06;

            sender.WriteAsync(new byte[] { 0x04 }, cts.Token).GetAwaiter().GetResult(); // EOT
            ok &= NextByte(sender, cts.Token) == 0x06;
            ok &= NextByte(sender, cts.Token) == 0x43; // 'C' for the empty header
            sender.WriteAsync(TransferFrame(0, Array.Empty<byte>(), oneK: false), cts.Token)
                .GetAwaiter().GetResult();
            ok &= NextByte(sender, cts.Token) == 0x06;

            receive.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ok = false;
            detail = ex.Message;
        }

        string expected = Path.Combine(dir, "szfile.bin");
        byte[] written = File.Exists(expected) ? File.ReadAllBytes(expected) : Array.Empty<byte>();
        Check("ymodem sz header receive into directory",
            ok && written.SequenceEqual(szPayload),
            $"ok={ok} length={written.Length} {detail}");
        Check("ymodem receive leaves no part file", !File.Exists(expected + ".part"));
    }
    finally
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch
        {
            // best effort
        }
    }
}

// A failed receive must not truncate the file that is already there.
{
    string dir = Path.Combine(TempPath(), "lumen-ymodem-cancel-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string target = Path.Combine(dir, "keep.bin");
        var original = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(target, original);

        var sender = new LoopChannel();
        var receiver = new LoopChannel();
        sender.Connect(receiver);
        receiver.Connect(sender);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receive = FileTransferEngine.RunAsync(
            new TransferOptions(TransferProtocol.Ymodem, TransferDirection.Receive, target),
            receiver, null, cts.Token);

        bool failed = false;
        try
        {
            _ = NextByte(sender, cts.Token); // 'C'

            var header = new byte[128];
            var name = Encoding.ASCII.GetBytes("keep.bin");
            Array.Copy(name, header, name.Length);
            var sizeField = Encoding.ASCII.GetBytes($"{original.Length} 0 0");
            Array.Copy(sizeField, 0, header, name.Length + 1, sizeField.Length);
            sender.WriteAsync(TransferFrame(0, header, oneK: false), cts.Token).GetAwaiter().GetResult();
            _ = NextByte(sender, cts.Token); // ACK header
            _ = NextByte(sender, cts.Token); // 'C'

            sender.WriteAsync(new byte[] { 0x18, 0x18 }, cts.Token).GetAwaiter().GetResult();
            receive.GetAwaiter().GetResult();
        }
        catch (TransferException)
        {
            failed = true;
        }
        catch (Exception)
        {
            failed = false;
        }

        Check("cancelled receive keeps existing file",
            failed && File.ReadAllBytes(target).SequenceEqual(original) && !File.Exists(target + ".part"),
            $"failed={failed} length={new FileInfo(target).Length}");
    }
    finally
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch
        {
            // best effort
        }
    }
}

// Mouse reporting modes
var mouseBuffer = new ScreenBuffer(80, 24);
var mouseParser = new VtParser(mouseBuffer);
mouseParser.Parse("\x1b[?1002h\x1b[?1006h");
Check("mouse button sgr mode",
    mouseBuffer.MouseTracking == MouseTrackingMode.Button &&
    mouseBuffer.MouseEncoding == MouseEncodingMode.Sgr,
    $"{mouseBuffer.MouseTracking}/{mouseBuffer.MouseEncoding}");
mouseParser.Parse("\x1b[?1002l\x1b[?1006l");
Check("mouse mode reset",
    mouseBuffer.MouseTracking == MouseTrackingMode.None &&
    mouseBuffer.MouseEncoding == MouseEncodingMode.Default,
    $"{mouseBuffer.MouseTracking}/{mouseBuffer.MouseEncoding}");
mouseParser.Parse("\x1b[?9h");
Check("mouse x10 mode", mouseBuffer.MouseTracking == MouseTrackingMode.X10, mouseBuffer.MouseTracking.ToString());
mouseParser.Parse("\x1b[?3h");
Check("deccolm 132", mouseBuffer.PreferredColumns == 132, mouseBuffer.PreferredColumns.ToString());
mouseParser.Parse("\x1b[?3l");
Check("deccolm 80", mouseBuffer.PreferredColumns == 80, mouseBuffer.PreferredColumns.ToString());

// Device attribute replies must not answer their own reply again.
{
    var daBuffer = new ScreenBuffer(80, 24);
    var daParser = new VtParser(daBuffer);
    var responses = new List<string>();
    daParser.Response = text => responses.Add(text);

    daParser.Parse("\x1b[?1;2c");
    Check("da reply is not answered", responses.Count == 0, string.Join("|", responses));

    daParser.Parse("\x1b[c");
    Check("da1 query answered", responses.Count == 1 && responses[0] == "\x1b[?1;2c", string.Join("|", responses));

    daParser.Parse("\x1b[>c");
    Check("da2 query answered", responses.Count == 2 && responses[1].StartsWith("\x1b[>0;", StringComparison.Ordinal),
        string.Join("|", responses));
}

// Unsupported private/intermediate sequences must not be reinterpreted.
{
    var strictBuffer = new ScreenBuffer(80, 24);
    var strictParser = new VtParser(strictBuffer);
    strictParser.Parse("\x1b[>4;2m");
    Check("unknown private sgr ignored",
        strictBuffer.PenFlags == CellFlags.None, strictBuffer.PenFlags.ToString());

    strictParser.Parse("AB\x1b[?u");
    Check("kitty keyboard reply ignored", strictBuffer.CursorCol == 2, strictBuffer.CursorCol.ToString());

    strictParser.Parse("\x1b[1$r");
    Check("decrqm ignored", strictBuffer.ScrollTop == 0 && strictBuffer.ScrollBottom == 23,
        $"{strictBuffer.ScrollTop}/{strictBuffer.ScrollBottom}");

    strictParser.Parse("\x1b[2 q");
    Check("decscusr applied", strictBuffer.CursorStyle == 2, strictBuffer.CursorStyle.ToString());
}

// Several private modes in one sequence must all take effect.
{
    var multiBuffer = new ScreenBuffer(80, 24);
    var multiParser = new VtParser(multiBuffer);
    multiParser.Parse("\x1b[?1000;1006h");
    Check("multi mode set",
        multiBuffer.MouseTracking == MouseTrackingMode.Normal &&
        multiBuffer.MouseEncoding == MouseEncodingMode.Sgr,
        $"{multiBuffer.MouseTracking}/{multiBuffer.MouseEncoding}");
    multiParser.Parse("\x1b[?25;7l");
    Check("multi mode reset", !multiBuffer.CursorVisible && !multiBuffer.AutoWrap,
        $"{multiBuffer.CursorVisible}/{multiBuffer.AutoWrap}");
}

// A control string must end on CAN/ST/ESC-other instead of freezing output.
{
    var stringBuffer = new ScreenBuffer(80, 24);
    var stringParser = new VtParser(stringBuffer);
    var titles = new List<string>();
    stringParser.TitleChanged = title => titles.Add(title);

    stringParser.Parse("\x1b]0;secret\x18ok");
    Check("osc aborted by can",
        titles.Count == 0 && stringBuffer.GetScreenLine(0).GetText().Contains("ok"),
        stringBuffer.GetScreenLine(0).GetText());

    stringParser.Parse("\x1b]0;title\x1b[1;1HX");
    Check("osc terminated by esc sequence",
        titles.Count == 0 && stringBuffer.GetScreenLine(0).GetText().StartsWith("X", StringComparison.Ordinal),
        stringBuffer.GetScreenLine(0).GetText());

    stringParser.Parse("\x1b_apc payload\x1b\\Y");
    string apcText = stringBuffer.GetScreenLine(0).GetText();
    Check("apc payload not printed", apcText.Contains('Y') && !apcText.Contains("apc"), apcText);
}

// Colon sub-parameters: styles and the optional colour-space slot.
{
    var colonBuffer = new ScreenBuffer(80, 24);
    var colonParser = new VtParser(colonBuffer);
    colonParser.Parse("\x1b[4:3m");
    Check("curly underline is only underline",
        colonBuffer.PenFlags.HasFlag(CellFlags.Underline) && !colonBuffer.PenFlags.HasFlag(CellFlags.Italic),
        colonBuffer.PenFlags.ToString());

    colonParser.Parse("\x1b[4:0m");
    Check("underline style 0 clears", !colonBuffer.PenFlags.HasFlag(CellFlags.Underline),
        colonBuffer.PenFlags.ToString());

    colonParser.Parse("\x1b[38:2::255:0:0m");
    Check("colon fg skips colourspace slot", colonBuffer.PenFg == TerminalPalette.Pack(255, 0, 0),
        colonBuffer.PenFg.ToString());

    colonParser.Parse("\x1b[38;5;196m");
    Check("semicolon indexed colour", colonBuffer.PenFg == colonBuffer.Palette.Colors[196],
        colonBuffer.PenFg.ToString());
}

// A combining mark belongs to the cell that just received a base character.
{
    var adjacentBuffer = new ScreenBuffer(4, 2);
    adjacentBuffer.Print('a');
    adjacentBuffer.Print('b');
    adjacentBuffer.Print('c');
    adjacentBuffer.Print('d'); // last column: pending wrap
    adjacentBuffer.Print(0x301);
    Check("combining after last column",
        adjacentBuffer.GetScreenLine(0).Cells[3].Combining is not null,
        adjacentBuffer.GetScreenLine(0).Cells[3].Combining ?? "null");

    var wideCombining = new ScreenBuffer(6, 2);
    wideCombining.Print(0x4E2D); // 中 occupies two cells
    wideCombining.Print(0x301);
    Check("combining after wide glyph",
        wideCombining.GetScreenLine(0).Cells[0].Combining is not null &&
        wideCombining.GetScreenLine(0).Cells[1].Combining is null,
        wideCombining.GetScreenLine(0).Cells[0].Combining ?? "null");
}

// Wide glyph pairs must never be left half-written by edits or erases.
{
    var wideOverwrite = new ScreenBuffer(6, 2);
    wideOverwrite.Print(0x4E2D);
    wideOverwrite.SetCursor(0, 0);
    wideOverwrite.Print('x');
    Check("narrow overwrite clears wide tail",
        wideOverwrite.GetScreenLine(0).Cells[0].Rune == 'x' &&
        (wideOverwrite.GetScreenLine(0).Cells[1].Flags & CellFlags.WideTail) == 0,
        $"rune={wideOverwrite.GetScreenLine(0).Cells[0].Rune} flags={wideOverwrite.GetScreenLine(0).Cells[1].Flags}");

    var wideDelete = new ScreenBuffer(6, 2);
    wideDelete.Print('a');
    wideDelete.Print(0x4E2D);
    wideDelete.Print('b');
    wideDelete.SetCursor(0, 1);
    wideDelete.DeleteChars(1);
    Check("delete keeps wide pairs consistent",
        (wideDelete.GetScreenLine(0).Cells[1].Flags & CellFlags.WideTail) == 0,
        wideDelete.GetScreenLine(0).Cells[1].Flags.ToString());
}

// Scroll counts are clamped to the scrolling region.
{
    var scrollBuffer = new ScreenBuffer(10, 5);
    for (int i = 0; i < 5; i++) scrollBuffer.PrintString("line\r\n");
    int before = scrollBuffer.ScrollbackCount;
    scrollBuffer.ScrollUp(99999);
    Check("scroll up clamped", scrollBuffer.ScrollbackCount - before <= 5,
        $"{before} -> {scrollBuffer.ScrollbackCount}");
}

// Erasing a whole line must clear its wrapped flag.
{
    var wrapBuffer = new ScreenBuffer(10, 3);
    wrapBuffer.PrintString("abcdefghij1234");
    wrapBuffer.SetCursor(0, 0);
    wrapBuffer.EraseInLine(2);
    Check("full line erase clears wrapped", !wrapBuffer.GetScreenLine(0).Wrapped);
}

// Reflow must keep the cursor where the user was typing and drop wide padding.
{
    var promptSource = new List<TerminalLine> { Line("$ ", 10) };
    var promptReflow = TerminalReflow.Reflow(promptSource, 20, cursorLine: 0, cursorColumn: 2);
    Check("reflow keeps cursor after trailing space",
        promptReflow.CursorLine == 0 && promptReflow.CursorColumn == 2,
        $"{promptReflow.CursorLine}/{promptReflow.CursorColumn}");

    var reflowSource = new List<TerminalLine>();
    var paddedLine = new TerminalLine(5);
    paddedLine.Cells[0] = new Cell { Rune = 0x4E2D, Flags = CellFlags.Wide };
    paddedLine.Cells[1] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
    paddedLine.Cells[2] = new Cell { Rune = 0x6587, Flags = CellFlags.Wide };
    paddedLine.Cells[3] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
    paddedLine.Cells[4] = new Cell { Rune = ' ', Flags = CellFlags.ReflowPadding };
    paddedLine.Wrapped = true;
    reflowSource.Add(paddedLine);
    var wideNext = new TerminalLine(5);
    wideNext.Cells[0] = new Cell { Rune = 0x5B57, Flags = CellFlags.Wide };
    wideNext.Cells[1] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
    reflowSource.Add(wideNext);

    var wideReflow = TerminalReflow.Reflow(reflowSource, 8, cursorLine: 1, cursorColumn: 2);
    Check("reflow drops wide padding",
        wideReflow.Lines[0].Cells[4].Rune == 0x5B57,
        wideReflow.Lines[0].GetText());
}

// Key encoding follows xterm for modifiers and application-cursor mode.
{
    var keyBuffer = new ScreenBuffer(80, 24);
    Check("ctrl+left sends modifier",
        Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control, keyBuffer)!) == "\x1b[1;5D",
        Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control, keyBuffer)!));

    keyBuffer.AppCursorKeys = true;
    Check("home honours app cursor keys",
        Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Home, System.Windows.Input.ModifierKeys.None, keyBuffer)!) == "\x1bOH");
    keyBuffer.AppCursorKeys = false;

    Check("alt+backspace sends esc del",
        TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Back, System.Windows.Input.ModifierKeys.Alt, keyBuffer)!
            .SequenceEqual(new byte[] { 0x1B, 0x7F }));

    Check("ctrl+slash sends unit separator",
        TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.OemQuestion, System.Windows.Input.ModifierKeys.Control, keyBuffer)!
            .SequenceEqual(new byte[] { 0x1F }));

    Check("ctrl+alt keeps escape prefix",
        TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.A,
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt,
            keyBuffer)!.SequenceEqual(new byte[] { 0x1B, 0x01 }));
}

// Encodings: gb18030 is its own code page and unknown names are rejected.
Check("gb18030 uses its own code page", EncodingUtil.Resolve("gb18030").CodePage == 54936,
    EncodingUtil.Resolve("gb18030").CodePage.ToString());
Check("gbk resolves to 936", EncodingUtil.Resolve("gbk").CodePage == 936,
    EncodingUtil.Resolve("gbk").CodePage.ToString());
Check("unknown encoding rejected", !EncodingUtil.TryResolve("klingon", out _));
var badEncoding = SessionProfile.CreateDefault();
badEncoding.Encoding = "klingon";
badEncoding.Normalize();
Check("profile rejects unknown encoding", badEncoding.Encoding == "utf-8", badEncoding.Encoding);

// RIS keeps the scrollback; LNM makes a line feed return to column 0.
{
    var risBuffer = new ScreenBuffer(20, 3);
    for (int i = 0; i < 6; i++)
    {
        risBuffer.PrintString($"line{i}");
        risBuffer.CarriageReturn();
        risBuffer.LineFeed();
    }
    int beforeRis = risBuffer.ScrollbackCount;
    new VtParser(risBuffer).Parse("\x1bc");
    Check("ris keeps scrollback",
        beforeRis > 0 && risBuffer.ScrollbackCount == beforeRis,
        $"{beforeRis} -> {risBuffer.ScrollbackCount}");

    var lnmBuffer = new ScreenBuffer(20, 3);
    var lnmParser = new VtParser(lnmBuffer);
    lnmParser.Parse("\x1b[20h");
    lnmBuffer.PrintString("abc");
    lnmParser.Parse("\n");
    Check("lnm makes lf return to column 0", lnmBuffer.CursorCol == 0, lnmBuffer.CursorCol.ToString());
    lnmParser.Parse("\x1b[!p");
    Check("soft reset clears lnm", !lnmBuffer.NewLineMode);
}

// Zero-width format characters and C1 controls must not occupy a cell.
{
    Check("zwj is zero width", TerminalText.Width(0x200D) == 0);
    Check("c1 control is zero width", TerminalText.Width(0x85) == 0);
    Check("watch emoji is wide", TerminalText.Width(0x231A) == 2);

    var zwjBuffer = new ScreenBuffer(10, 2);
    zwjBuffer.Print('a');
    zwjBuffer.Print(0x200D);
    zwjBuffer.Print(0x85);
    zwjBuffer.Print('b');
    Check("zero width characters do not advance the cursor",
        zwjBuffer.CursorCol == 2 && zwjBuffer.GetScreenLine(0).Cells[1].Rune == 'b',
        $"col={zwjBuffer.CursorCol} cell={zwjBuffer.GetScreenLine(0).Cells[1].Rune}");
}

// Option parsing: colour needs the full pattern form, @ must be escaped, cooldown
// must be a bare integer.
Check("highlight color without pattern rejected",
    !AutomationTextParser.TryParseHighlightRules(
        "@highlight color=#00FF00\n!foo => #22D3EE", out _, out _));
Check("unescaped leading at rejected",
    !AutomationTextParser.TryParseExpectRules("@pattern => r", out _, out _));
Check("escaped leading at accepted",
    AutomationTextParser.TryParseExpectRules(@"\@pattern => r", out var atRules, out _) &&
    atRules.Count == 1 && atRules[0].Pattern.StartsWith('@'),
    atRules.Count.ToString());
Check("cooldown rejects a signed value",
    !AutomationTextParser.TryParseExpectRules("@expect cooldown=+1000\nPassword: => admin", out _, out _));
Check("cooldown accepts a plain value",
    AutomationTextParser.TryParseExpectRules("@expect cooldown=1000\nPassword: => admin", out var cooldownRules, out _) &&
    cooldownRules.Count == 1 && cooldownRules[0].CooldownMs == 1000);

// JSON shape: enums by name plus a schema version, while old numeric files load.
{
    var shapeProfile = SessionProfile.CreateDefault("json shape");
    shapeProfile.TransportKind = SessionTransportKind.NamedPipe;
    shapeProfile.Serial.StopBits = SerialStopBits.OnePointFive;
    string shapeJson = System.Text.Json.JsonSerializer.Serialize(
        shapeProfile, Lumen.Services.JsonDefaults.Store);
    Check("enums and schema are serialized by name",
        shapeJson.Contains("\"transportKind\": \"namedPipe\"", StringComparison.Ordinal) &&
        shapeJson.Contains("\"stopBits\": \"onePointFive\"", StringComparison.Ordinal) &&
        shapeJson.Contains("\"schemaVersion\": 2", StringComparison.Ordinal),
        shapeJson.Split('\n').FirstOrDefault() ?? "");

    const string legacyJson =
        "{\"id\":\"legacy-1\",\"name\":\"legacy\",\"transportKind\":1," +
        "\"serial\":{\"portName\":\"COM3\",\"baudRate\":9600,\"stopBits\":1}}";
    var legacyProfile = System.Text.Json.JsonSerializer.Deserialize<SessionProfile>(
        legacyJson, Lumen.Services.JsonDefaults.Store)!;
    legacyProfile.Normalize();
    Check("legacy numeric enums still load",
        legacyProfile.TransportKind == SessionTransportKind.NamedPipe &&
        legacyProfile.Serial.StopBits == SerialStopBits.OnePointFive &&
        legacyProfile.SchemaVersion == Lumen.Services.JsonDefaults.CurrentSchemaVersion,
        $"{legacyProfile.TransportKind}/{legacyProfile.Serial.StopBits}/{legacyProfile.SchemaVersion}");
}

// Regex handling: one option set for validation and runtime, catastrophic patterns
// rejected at import time, and Normalize disables rules that cannot run.
Check("regex validation matches case-insensitively",
    RegexFactory.TryCompile("error", out var compiledRule, out _) && compiledRule.IsMatch("ERROR"));
Check("catastrophic regex rejected",
    !RegexFactory.TryCompile("(a+)+$", out _, out string catastrophicError), catastrophicError);
Check("invalid regex rejected",
    !RegexFactory.TryCompile("[", out _, out _));

var invalidRuleProfile = SessionProfile.CreateDefault("bad rules");
invalidRuleProfile.ExpectRules.Add(new ExpectRule
{
    Pattern = "(a+)+$",
    IsRegex = true,
    Response = "x",
    Enabled = true
});
invalidRuleProfile.HighlightRules.Add(new HighlightRule
{
    Pattern = "[",
    IsRegex = true,
    Color = "#00FF00",
    Enabled = true
});
invalidRuleProfile.Normalize();
Check("normalize disables rules that cannot run",
    !invalidRuleProfile.ExpectRules[0].Enabled && !invalidRuleProfile.HighlightRules[0].Enabled,
    $"{invalidRuleProfile.ExpectRules[0].Enabled}/{invalidRuleProfile.HighlightRules[0].Enabled}");
Check("hex colour helper agrees", 
    ColorText.IsHexColor("#A1b2C3") && !ColorText.IsHexColor("red") && !ColorText.IsHexColor(null));



// Expect rules must see the visible text, not the colour codes around it.
{
    var stripper = new VtTextStripper();
    string first = stripper.Strip("logi");
    string second = stripper.Strip("\x1b[32mn: ");
    Check("stripper removes colour codes across chunks",
        first == "logi" && second == "n: " && (first + second) == "login: ",
        $"[{first}][{second}]");
    Check("stripper removes osc payload",
        stripper.Strip("\x1b]0;title\aok") == "ok", stripper.Strip("\x1b]0;title\aok"));
    stripper.Reset();
    Check("stripper handles a split sequence",
        stripper.Strip("a\x1b[") == "a" && stripper.Strip("32mb") == "b");

    var stripAutomation = new AutomationRuntime();
    string stripResponse = "";
    stripAutomation.SendText = text => stripResponse = text;
    stripAutomation.Update(
        new[] { new ExpectRule { Pattern = "login:", IsRegex = false, Response = "admin" } },
        Array.Empty<HighlightRule>());
    stripAutomation.Feed("logi\x1b[32mn: ");
    Check("expect mode matches through colour codes", stripResponse == "admin\r", stripResponse);
}

// The transfer channel wakes a reader on arrival instead of counting one
// semaphore signal per byte.
{
    using var channel = new TransportTransferChannel(new RecordingTransport());
    channel.Push(new byte[] { 0x01, 0x02, 0x03, 0x04 });
    int b1 = channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult();
    int b2 = channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult();
    byte[] remaining = channel.TakeRemaining();
    int timedOut = channel.ReadByteAsync(50, CancellationToken.None).GetAwaiter().GetResult();
    Check("transfer channel reads in order",
        b1 == 1 && b2 == 2 && remaining.SequenceEqual(new byte[] { 3, 4 }) && timedOut == -1,
        $"{b1},{b2},remaining={string.Join(',', remaining)},timeout={timedOut}");

    channel.Push(new byte[] { 9 });
    channel.Abort();
    Check("aborted channel reports end of data",
        channel.ReadByteAsync(1000, CancellationToken.None).GetAwaiter().GetResult() == -1);

    bool abortedWriteRejected = false;
    try
    {
        channel.WriteAsync(new byte[] { 1 }, CancellationToken.None).GetAwaiter().GetResult();
    }
    catch (IOException)
    {
        abortedWriteRejected = true;
    }
    Check("aborted channel rejects writes", abortedWriteRejected);
}

// The scrollback grows with the window width, so its line budget is capped by
// memory, and reflow jobs are validated with a change counter instead of hashing.
{
    var budgetBuffer = new ScreenBuffer(400, 5) { ScrollbackLimit = 100000 };
    int cap = budgetBuffer.ScrollbackLimit;
    int expected = ScreenBuffer.MaxScrollbackLinesFor(400);
    Check("scrollback respects the memory budget",
        cap == expected && cap < 100000, $"cap={cap} expected={expected}");

    var narrowBuffer = new ScreenBuffer(80, 5) { ScrollbackLimit = 100000 };
    Check("scrollback allows more lines when narrow",
        narrowBuffer.ScrollbackLimit > cap, $"{narrowBuffer.ScrollbackLimit} vs {cap}");

    var versionBuffer = new ScreenBuffer(40, 5);
    var versionParser = new VtParser(versionBuffer);
    long before = versionBuffer.Version;
    versionParser.Parse("hello");
    Check("parse bumps the buffer version", versionBuffer.Version > before,
        $"{before} -> {versionBuffer.Version}");

    versionBuffer.Resize(20, 5);
    var reflowJob = new ScreenBuffer.ReflowJob(
        new List<TerminalLine>(), 0, 0, versionBuffer.Columns, versionBuffer.Rows,
        versionBuffer.Version);
    Check("an unchanged buffer accepts the reflow job", versionBuffer.IsReflowJobValid(reflowJob));
    versionParser.Parse("more");
    Check("a changed buffer invalidates the reflow job", !versionBuffer.IsReflowJobValid(reflowJob));
}

// Session input lock blocks every transmit path.
var recording = new RecordingTransport();
var lockProfile = SessionProfile.CreateDefault("lock test");
lockProfile.AutoLog = false;
using (var lockSession = new TerminalSession(
           lockProfile, recording, new AppSettings { AutoLog = false }))
{
    lockSession.ConnectAsync().GetAwaiter().GetResult();
    lockSession.SendText("A");
    lockSession.InputLocked = true;
    lockSession.SendText("B");
    bool lockedWrite = lockSession.SendBytes(new byte[] { 0x43 });
    Check("session input lock",
        !lockedWrite && Encoding.UTF8.GetString(recording.Sent.ToArray()) == "A",
        Encoding.UTF8.GetString(recording.Sent.ToArray()));
}

// Script expect must not reuse output already matched by an earlier step.
var echoTransport = new RecordingTransport();
var echoProfile = SessionProfile.CreateDefault("expect cursor test");
echoProfile.AutoLog = false;
using (var echoSession = new TerminalSession(
           echoProfile, echoTransport, new AppSettings { AutoLog = false }))
{
    echoSession.ConnectAsync().GetAwaiter().GetResult();

    // Deterministic clock: only the poll delay advances it, so a negative wait
    // finishes after one iteration instead of sleeping on the wall clock.
    long echoNow = 0;
    echoSession.Clock = () => echoNow;
    echoSession.PollDelay = (_, _) =>
    {
        echoNow += 1000;
        return Task.CompletedTask;
    };

    echoTransport.Emit("Switch# ");
    bool firstMatch = echoSession.WaitForOutputAsync(
        "Switch#", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
    bool staleMatch = echoSession.WaitForOutputAsync(
        "Switch#", isRegex: false, 150, CancellationToken.None).GetAwaiter().GetResult();
    echoTransport.Emit("Switch# ");
    bool nextMatch = echoSession.WaitForOutputAsync(
        "Switch#", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
    Check("expect consumes matched output", firstMatch && !staleMatch && nextMatch,
        $"{firstMatch}/{staleMatch}/{nextMatch}");

    echoTransport.Emit("old prompt");
    echoSession.MarkExpectBoundary();
    bool beforeBoundary = echoSession.WaitForOutputAsync(
        "old prompt", isRegex: false, 150, CancellationToken.None).GetAwaiter().GetResult();
    echoTransport.Emit("old prompt");
    bool afterBoundary = echoSession.WaitForOutputAsync(
        "old prompt", isRegex: false, 500, CancellationToken.None).GetAwaiter().GetResult();
    Check("expect boundary excludes pre-send output", !beforeBoundary && afterBoundary,
        $"{beforeBoundary}/{afterBoundary}");
}

// Named pipe transport
Check("named pipe normalize",
    NamedPipeTransport.NormalizePipeName(@"\\.\pipe\com_1") == "com_1" &&
    NamedPipeTransport.NormalizePipeName("pipe:com_2") == "com_2");
string pipeName = "lumen-test-" + Guid.NewGuid().ToString("N");
var pipeServer = new NamedPipeServerStream(
    pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
var pipeTransport = new NamedPipeTransport(pipeName);
try
{
    var pipeReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    pipeTransport.DataReceived += data => pipeReceived.TrySetResult(data.ToArray());
    var openTask = pipeTransport.OpenAsync();
    var acceptTask = pipeServer.WaitForConnectionAsync();
    Task.WhenAll(openTask, acceptTask).GetAwaiter().GetResult();

    pipeServer.WriteByte(0xA5);
    pipeServer.Flush();
    bool pipeRx = pipeReceived.Task.Wait(3000) &&
                  pipeReceived.Task.Result.Length == 1 &&
                  pipeReceived.Task.Result[0] == 0xA5;
    Check("named pipe receive", pipeRx);

    var pipeRead = Task.Run(() =>
    {
        var buffer = new byte[2];
        int read = 0;
        while (read < 2)
        {
            int n = pipeServer.Read(buffer, read, 2 - read);
            if (n <= 0) break;
            read += n;
        }
        return buffer;
    });
    pipeTransport.Write(new byte[] { 0x5A, 0x6B });
    bool pipeTx = pipeRead.Wait(3000) &&
                  pipeRead.Result[0] == 0x5A && pipeRead.Result[1] == 0x6B;
    Check("named pipe send", pipeTx);
}
catch (Exception ex)
{
    Check("named pipe transport", false, ex.Message);
}
finally
{
    pipeTransport.Dispose();
    pipeServer.Dispose();
}

// Automation rules and script DSL
Check("expect lines parse",
    AutomationTextParser.TryParseExpectRules(
        "Password: => admin\n!+Switch> => enable", out var expectRules, out _)
    && expectRules.Count == 2
    && expectRules[0].IsRegex && expectRules[0].Once
    && !expectRules[1].IsRegex && !expectRules[1].Once,
    string.Join(",", expectRules.Select(r => $"{r.Pattern}/{r.IsRegex}/{r.Once}")));
Check("bad expect line rejected",
    !AutomationTextParser.TryParseExpectRules("missing separator", out _, out _));
Check("highlight lines parse",
    AutomationTextParser.TryParseHighlightRules(
        "ERROR|fail => #F85149\n!Switch# => #22D3EE", out var highlightRules, out _)
    && highlightRules.Count == 2
    && highlightRules[0].IsRegex && !highlightRules[1].IsRegex,
    string.Join(",", highlightRules.Select(r => r.Pattern)));
Check("bad highlight color rejected",
    !AutomationTextParser.TryParseHighlightRules("ERROR => red", out _, out _));

var automation = new AutomationRuntime();
string automationResponse = "";
automation.SendText = text => automationResponse = text;
automation.Update(expectRules, highlightRules);
automation.Feed("User Access Verification\r\nPassword: ");
Check("expect response", automationResponse == "admin\r", automationResponse);
automationResponse = "";
automation.Feed("Password: ");
Check("expect once", automationResponse.Length == 0, automationResponse);
Check("highlight runtime", automation.Highlights.Count == 2 &&
    automation.Highlights[0].Regex.IsMatch("an ERROR occurred") &&
    automation.Highlights[1].Regex.IsMatch("Switch#"));

int oldAutomationVersion = automation.Version;
automation.Update(expectRules, highlightRules);
Check("automation version bumps on rule edit", automation.Version > oldAutomationVersion,
    $"{oldAutomationVersion} -> {automation.Version}");

// A repeatable rule must not keep matching a prompt that was already consumed.
var repeatAutomation = new AutomationRuntime();
int repeatResponses = 0;
repeatAutomation.SendText = _ => repeatResponses++;
repeatAutomation.Update(new[]
{
    new ExpectRule
    {
        Pattern = "ready",
        IsRegex = false,
        Response = "go",
        Once = false,
        CooldownMs = 0
    }
}, null);
repeatAutomation.Feed("device ready\r\n");
repeatAutomation.Feed("unrelated output");
Check("expect repeat consumes matched text", repeatResponses == 1, repeatResponses.ToString());

// The editable rule text must preserve flags, delimiters and non-default options.
var roundTripRules = new List<ExpectRule>
{
    new()
    {
        Pattern = "+5V",
        IsRegex = false,
        Response = "ok",
        AppendEnter = false,
        Once = false,
        CooldownMs = 0,
        Enabled = false
    },
    new() { Pattern = "a=>b", IsRegex = true, Response = "c=>d" },
    new() { Pattern = "#", IsRegex = false, Response = "hash" },
    new() { Pattern = "@expect", IsRegex = true, Response = "at" }
};
string roundTripText = AutomationTextParser.BuildExpectRules(roundTripRules);
bool roundTripParsed = AutomationTextParser.TryParseExpectRules(
    roundTripText, out var roundTripResult, out string roundTripError);
Check("expect rule text round-trip",
    roundTripParsed && roundTripResult.Count == 4 &&
    roundTripResult[0].Pattern == "+5V" &&
    !roundTripResult[0].IsRegex && !roundTripResult[0].Once &&
    !roundTripResult[0].AppendEnter && roundTripResult[0].CooldownMs == 0 &&
    !roundTripResult[0].Enabled &&
    roundTripResult[1].Pattern == "a=>b" && roundTripResult[1].Response == "c=>d" &&
    roundTripResult[2].Pattern == "#" && !roundTripResult[2].IsRegex &&
    roundTripResult[3].Pattern == "@expect",
    roundTripError + "\n" + roundTripText);

var roundTripHighlights = new List<HighlightRule>
{
    new() { Pattern = "#", IsRegex = false, Color = "#F85149", Enabled = false },
    new() { Pattern = "a=>b", IsRegex = true, Color = "#22D3EE" },
    new() { Pattern = "@highlight", IsRegex = true, Color = "#F0B429" }
};
string highlightText = AutomationTextParser.BuildHighlightRules(roundTripHighlights);
bool highlightParsed = AutomationTextParser.TryParseHighlightRules(
    highlightText, out var highlightResult, out string highlightError);
Check("highlight rule text round-trip",
    highlightParsed && highlightResult.Count == 3 &&
    highlightResult[0].Pattern == "#" && !highlightResult[0].IsRegex &&
    !highlightResult[0].Enabled && highlightResult[0].Color == "#F85149" &&
    highlightResult[1].Pattern == "a=>b" &&
    highlightResult[2].Pattern == "@highlight",
    highlightError + "\n" + highlightText);

var exactRules = new List<ExpectRule>
{
    new()
    {
        Pattern = " leading ",
        IsRegex = false,
        Response = " response\nline2 ",
        AppendEnter = false,
        Once = false,
        CooldownMs = 0,
        Enabled = false
    },
    new() { Pattern = "a\\=>b", IsRegex = true, Response = "x" },
    new() { Pattern = " ", IsRegex = false, Response = "space" }
};
string exactText = AutomationTextParser.BuildExpectRules(exactRules);
bool exactParsed = AutomationTextParser.TryParseExpectRules(
    exactText, out var exactResult, out string exactError);
Check("expect exact rule round-trip",
    exactParsed && exactResult.Count == 3 &&
    exactResult[0].Pattern == " leading " &&
    exactResult[0].Response == " response\nline2 " &&
    !exactResult[0].IsRegex && !exactResult[0].Once &&
    !exactResult[0].AppendEnter && exactResult[0].CooldownMs == 0 &&
    !exactResult[0].Enabled &&
    exactResult[1].Pattern == "a\\=>b" &&
    exactResult[2].Pattern == " " && !exactResult[2].IsRegex,
    exactError + "\n" + exactText);

var exactHighlights = new List<HighlightRule>
{
    new() { Pattern = " padded ", IsRegex = false, Color = "#F85149", Enabled = false }
};
string exactHighlightText = AutomationTextParser.BuildHighlightRules(exactHighlights);
bool exactHighlightParsed = AutomationTextParser.TryParseHighlightRules(
    exactHighlightText, out var exactHighlightResult, out string exactHighlightError);
Check("highlight exact rule round-trip",
    exactHighlightParsed && exactHighlightResult.Count == 1 &&
    exactHighlightResult[0].Pattern == " padded " &&
    !exactHighlightResult[0].IsRegex &&
    !exactHighlightResult[0].Enabled &&
    exactHighlightResult[0].Color == "#F85149",
    exactHighlightError + "\n" + exactHighlightText);

Check("bad expect options rejected",
    !AutomationTextParser.TryParseExpectRules(
        "@expect cooldown=999999\nx => y", out _, out _));
Check("exact expect requires quoted pattern",
    !AutomationTextParser.TryParseExpectRules("@expect pattern=unquoted", out _, out _));
Check("exact expect requires pattern",
    !AutomationTextParser.TryParseExpectRules("@expect response=\"x\"", out _, out _));
Check("orphan expect options rejected",
    !AutomationTextParser.TryParseExpectRules("@expect enabled=false", out _, out _));

var invalidAutomation = new AutomationRuntime();
invalidAutomation.Update(new[] { new ExpectRule { Pattern = "(", IsRegex = true } }, null);
Check("invalid automation regex reported",
    invalidAutomation.LastError is not null && !invalidAutomation.HasExpectRules);

var postedAutomation = new AutomationRuntime();
var postedResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
postedAutomation.SendText = text => postedResponse.TrySetResult(text);
postedAutomation.Update(new[]
{
    new ExpectRule { Pattern = "Password:", IsRegex = false, Response = "admin", Once = true }
}, null);
postedAutomation.Post("Password: ");
Check("automation worker processes queued text",
    postedResponse.Task.Wait(1000) && postedResponse.Task.Result == "admin\r",
    postedResponse.Task.Status.ToString());
postedAutomation.Dispose();

// Hand-edited/imported JSON can contain explicit nulls despite the model defaults.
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
Check("profile normalize repairs nulls",
    malformed.Serial is not null &&
    malformed.QuickCommands is not null &&
    malformed.ExpectRules is not null &&
    malformed.HighlightRules is not null &&
    malformed.Id.Length > 0 && malformed.Name.Length > 0,
    $"id={malformed.Id} name={malformed.Name}");
var clonedMalformed = new SessionProfile
{
    Serial = null!,
    QuickCommands = null!,
    ExpectRules = null!,
    HighlightRules = null!
}.Clone();
Check("profile clone is null safe",
    clonedMalformed.Serial is not null &&
    clonedMalformed.QuickCommands is not null &&
    clonedMalformed.ExpectRules is not null &&
    clonedMalformed.HighlightRules is not null);

// Clone must be an independent, identical copy of every field.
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

    Check("clone is independent",
        cloneSource.QuickCommands[0].Name == "a" &&
        cloneSource.Serial.BaudRate == 115200 &&
        cloneSource.ExpectRules[0].Response == "go",
        $"{cloneSource.QuickCommands[0].Name}/{cloneSource.Serial.BaudRate}/{cloneSource.ExpectRules[0].Response}");

    string sourceJson = System.Text.Json.JsonSerializer.Serialize(
        cloneSource, Lumen.Services.JsonDefaults.Store);
    string cloneJson = System.Text.Json.JsonSerializer.Serialize(
        cloneSource.Clone(), Lumen.Services.JsonDefaults.Store);
    Check("clone serializes identically", sourceJson == cloneJson);
}

// The static vendor catalog must not be mutable through its exposed commands.
{
    var vendor = VendorCatalog.Find("cisco");
    var first = vendor.QuickCommands.FirstOrDefault();
    Check("vendor exposes quick commands", first is not null);
    if (first is not null)
    {
        first.Name = "mutated";
        var again = VendorCatalog.Find("cisco").QuickCommands.First();
        Check("vendor quick commands are copies", again.Name != "mutated", again.Name);
    }
}

Check("script parse",
    AutomationScript.TryParse(
        "sendline enable\nwait 50\nexpect @500 Password: 500\nlog ready", out var scriptSteps, out _)
    && scriptSteps.Count == 4
    && scriptSteps[0].Kind == ScriptStepKind.SendLine
    && scriptSteps[1].Kind == ScriptStepKind.Wait
    && scriptSteps[2].Kind == ScriptStepKind.Expect
    && scriptSteps[2].TimeoutMs == 500
    && scriptSteps[2].Text == "Password: 500"
    && scriptSteps[3].Kind == ScriptStepKind.Log);
Check("expect keeps a trailing number in the pattern",
    AutomationScript.TryParse("expect Listening on port 80", out var trailingSteps, out _) &&
    trailingSteps.Count == 1 &&
    trailingSteps[0].Text == "Listening on port 80" &&
    trailingSteps[0].TimeoutMs == AutomationScript.DefaultExpectTimeoutMs,
    trailingSteps.Count > 0 ? $"{trailingSteps[0].Text}/{trailingSteps[0].TimeoutMs}" : "no step");
Check("expect timeout aborts by default",
    AutomationScript.TryParse("expect @200 ready", out var abortSteps, out _) &&
    abortSteps.Count == 1 && !abortSteps[0].ContinueOnTimeout);
Check("expect? continues on timeout",
    AutomationScript.TryParse("expect? @200 ready", out var continueSteps, out _) &&
    continueSteps.Count == 1 && continueSteps[0].ContinueOnTimeout && continueSteps[0].IsRegex);
Check("expect!? is literal and continues",
    AutomationScript.TryParse("expect!? @250 ADC 1023", out var literalContinue, out _) &&
    literalContinue.Count == 1 &&
    !literalContinue[0].IsRegex &&
    literalContinue[0].ContinueOnTimeout &&
    literalContinue[0].Text == "ADC 1023",
    literalContinue.Count > 0 ? literalContinue[0].Text : "no step");
Check("send keeps leading and trailing spaces",
    AutomationScript.TryParse("send  x  ", out var spacedSteps, out _) &&
    spacedSteps.Count == 1 && spacedSteps[0].Text == " x  ",
    spacedSteps.Count > 0 ? $"[{spacedSteps[0].Text}]" : "no step");
Check("bad script rejected", !AutomationScript.TryParse("bogus command", out _, out _));
Check("expect explicit timeout",
    AutomationScript.TryParse("expect @500 Password: 500", out var timedSteps, out _) &&
    timedSteps.Count == 1 &&
    timedSteps[0].Text == "Password: 500" &&
    timedSteps[0].TimeoutMs == 500);
Check("expect literal explicit timeout",
    AutomationScript.TryParse("expect! @250 ADC 1023", out var literalSteps, out _) &&
    literalSteps.Count == 1 &&
    literalSteps[0].Text == "ADC 1023" &&
    !literalSteps[0].IsRegex &&
    literalSteps[0].TimeoutMs == 250);
Check("script accepts tab separators",
    AutomationScript.TryParse("sendline\tenable", out var tabSteps, out _) &&
    tabSteps.Count == 1 &&
    tabSteps[0].Kind == ScriptStepKind.SendLine &&
    tabSteps[0].Text == "enable");

// XAML smoke test: load every overlay view so broken resources or bindings fail here.
Exception? uiError = null;
var uiThread = new Thread(() =>
{
    try
    {
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Lumen;component/Themes/Colors.xaml")
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Lumen;component/Themes/Controls.xaml")
        });

        _ = new Lumen.Views.SendBytesView(Encoding.UTF8, connected: true);
        _ = new Lumen.Views.SettingsView(new AppSettings());
        _ = new Lumen.Views.SessionEditorView(SessionProfile.CreateDefault(), new List<SerialPortInfo>(), isNew: true);
        _ = new Lumen.Views.NamedPipeConnectView();
        _ = new Lumen.Views.AutomationView(SessionProfile.CreateDefault());
        _ = new Lumen.MainWindow(new AppSettings(), new SessionStore(), Array.Empty<string>());
        using (var demoSpan = new TerminalSession(
                   SessionProfile.CreateDefault("ui transfer", "ui"), new DemoTransport(), new AppSettings()))
        {
            _ = new Lumen.Views.FileTransferView(demoSpan, connected: true);
        }
        _ = new Lumen.Controls.HexView();
        app.Shutdown();
    }
    catch (Exception ex)
    {
        uiError = ex;
    }
});
uiThread.SetApartmentState(ApartmentState.STA);
uiThread.Start();
if (!uiThread.Join(TimeSpan.FromSeconds(20)))
{
    Check("xaml views load", false, "UI thread timed out");
}
else
{
    Check("xaml views load", uiError is null, uiError?.ToString() ?? "");
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;

sealed class RecordingTransport : ITerminalTransport
{
    public List<byte> Sent { get; } = new();
    public bool IsOpen { get; private set; }
    public bool IsReconnecting => false;
    public string DisplayName => "recording";
    public long BytesReceived => 0;
    public long BytesSent => Sent.Count;

#pragma warning disable CS0067
    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string>? Disconnected;
    public event Action? Reconnected;
#pragma warning restore CS0067

    public Task OpenAsync()
    {
        IsOpen = true;
        return Task.CompletedTask;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        foreach (byte value in data) Sent.Add(value);
    }

    public Task SendBreakAsync(int durationMs) => Task.CompletedTask;
    public void SetDtr(bool enabled) { }
    public void SetRts(bool enabled) { }

    public void Emit(string text) => DataReceived?.Invoke(Encoding.UTF8.GetBytes(text));

    public void Dispose()
    {
        IsOpen = false;
    }
}

sealed class LoopChannel : ITransferChannel
{
    private readonly object _gate = new();
    private readonly Queue<byte> _queue = new();
    private readonly SemaphoreSlim _available = new(0);
    private LoopChannel? _peer;

    public void Connect(LoopChannel peer) => _peer = peer;

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var peer = _peer ?? throw new IOException("loop channel not connected");
        peer.Push(data.Span);
        return Task.CompletedTask;
    }

    public async Task<int> ReadByteAsync(int timeoutMs, CancellationToken token)
    {
        if (!await _available.WaitAsync(Math.Max(1, timeoutMs), token))
        {
            return -1;
        }
        lock (_gate)
        {
            return _queue.Count > 0 ? _queue.Dequeue() : -1;
        }
    }

    private void Push(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            foreach (byte value in data) _queue.Enqueue(value);
        }
        _available.Release(data.Length);
    }
}
