using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Lumen.Core;
using Lumen.Serial;
using Lumen.Ssh;

if (args is ["--profile-add", var destinationPath, var profileName])
{
    _ = await ProfileStore.UpdateAsync(destinationPath, items =>
    {
        // Give the other process time to reach the transaction while this lease is held.
        Thread.Sleep(250);
        return [..items, new SessionProfile(profileName, Id: Guid.NewGuid())];
    });
    return 0;
}

if (args is ["--host-key-edit", var keyPath, var host, var operation, var ready])
{
    var keys = new HostKeys(keyPath);
    var endpoint = new SshEndpoint(host, 22, "tester");
    if (operation == "forget")
    {
        System.IO.File.WriteAllText(ready, "");
        await keys.ForgetAsync(endpoint);
    }
    else
    {
        await keys.VerifyAsync(endpoint, TestHostKey(host), (_, _) =>
        {
            System.IO.File.WriteAllText(ready, "");
            return Task.FromResult(true);
        }, default);
    }
    return 0;
}

if (args.Length >= 3 && args[0] == "--ssh-check")
{
    try
    {
        string destination = args[1].StartsWith("ssh ", StringComparison.Ordinal) ? args[1] : "ssh " + args[1];
        await LiveSshCheck.RunAsync(SshEndpoint.Parse(destination), args[2..]);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
        return 2;
    }
}

if (args.Length is 2 or 3 && args[0] == "--probe")
{
    Console.WriteLine("Enumerated: " + string.Join(", ", WindowsSerial.Ports()));
    try
    {
        using var openTime = new CancellationTokenSource(args.Length == 3 ? int.Parse(args[2]) : 8000);
        await using var port = (WindowsSerial)await WindowsSerial.OpenAsync(args[1], new(), openTime.Token);
        Console.WriteLine("Opened " + args[1] + "; DSR = " + port.GetDsr());
        port.ChangeBaud(9600);
        port.ChangeBaud(115200);
        Console.WriteLine("Changed baud to 9600 and restored 115200 on the live handle.");
        using var readTime = new CancellationTokenSource(300);
        try { Console.WriteLine($"Read {await port.ReadAsync(new byte[16], readTime.Token)} byte(s)."); }
        catch (OperationCanceledException) { Console.WriteLine("Pending read canceled."); }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("Open canceled by the probe deadline.");
        return 3;
    }
    catch (Exception ex)
    {
        Console.WriteLine(ex.GetType().Name + ": " + ex.Message +
            (ex is Win32Exception native ? $" (Win32 {native.NativeErrorCode})" : ""));
        return 2;
    }
    return 0;
}

string root = Path.Combine(Path.GetTempPath(), "lumen-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = new List<(string Name, Func<Task> Body)>
{
    ("UTF-8 and GB18030 split decoding, supplementary CJK, wrapping", EncodingTest),
    ("VT edits, LF/CR, scrollback limit, modes and colors", Vt),
    ("Terminal snapshots reuse unchanged rows and isolate edits", TerminalSnapshots),
    ("Ghostty retains history across reconnect and tracks evicted rows", TerminalHistory),
    ("Terminal keys, line endings and arbitrary bytes", Input),
    ("COM enumeration, invalid configuration and missing port", Native),
    ("Connection lifecycle, pending read/write cancellation and stale sends", Lifecycle),
    ("Backoff timing, reconnection and manual stop", Reconnect),
    ("Paste echo and script Expect", Automation),
    ("Device status replies unblock script and paste while preserving lock and transfer ownership", AutomationReplies),
    ("A transient reply write failure does not stop terminal replies", ReplyWriteFailure),
    ("Raw/text log and disconnect flush", Logging),
    ("Profile round trip and failed atomic write", Profiles),
    ("Invalid entry blocks updates to the entire saved file", InvalidSavedProfiles),
    ("Duplicate profile identities and names cannot replace saved bytes", DuplicateProfiles),
    ("Concurrent profile writers in separate processes preserve both changes", ConcurrentProfiles),
    ("SSH endpoint parser, profiles and host key pinning", SshSettings),
    ("Concurrent SSH host key changes in separate processes preserve all edits", ConcurrentHostKeys),
    ("PTY viewport follows active link and reconnect", Pty),
    ("Exclusive protocol writer", Exclusive),
    ("CRC reference vector", () => { Expect(Modem.Check("123456789"u8, true) == 0x31c3); return Task.CompletedTask; }),
    ("XMODEM CRC default padding and checksum option", Xmodem),
    ("XMODEM-1K retransmission and explicit padding removal", Xmodem1K),
    ("XMODEM and YMODEM final ACK retries preserve trailing terminal data", FinalAck),
    ("YMODEM exact length, block-zero handshake and empty file", Ymodem),
    ("YMODEM rejects bad length and preserves destination", BadLength),
    ("Receive overwrite refusal and approval", Overwrite),
    ("Receive cancellation/timeout preserves existing file and removes owned temp", FailedReceive)
};
int failures = 0;
try
{
    foreach (var (name, test) in checks)
    {
        try { await test().WaitAsync(TimeSpan.FromSeconds(12)); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { Console.WriteLine("FAIL " + name + ": " + ex); failures++; }
    }
}
finally { Directory.Delete(root, true); }
Console.WriteLine($"{checks.Count - failures}/{checks.Count} passed");
return failures == 0 ? 0 : 1;

Task EncodingTest()
{
    foreach (string name in new[] { "UTF-8", "GB18030" })
    {
        using var vt = new Terminal(5, 4, 10, name);
        foreach (byte b in TerminalEncoding.Get(name).GetBytes("A中文𠀀"))
            vt.Feed([b]);
        Expect(Terminal.Text(vt.At(0)) == "A中文");
        Expect(vt.At(0)[2].Text == Cell.Continuation);
        Expect(Terminal.Text(vt.At(1)) == "𠀀");
    }
    return Task.CompletedTask;
}

Task Vt()
{
    using var vt = new Terminal(8, 3, 2, "UTF-8");
    vt.Feed("ab\nC\rD"u8);
    Expect(Terminal.Text(vt.At(1)) == "D C");
    vt.Feed("\x1b[H\x1b[31mX\x1b[0m\x1b[?1h\x1b[?2004h"u8);
    Expect(vt.At(0)[0].Style.Foreground == 1 && vt.ApplicationCursor && vt.BracketedPaste);
    vt.Feed("\x1b[?1049hALT\x1b[?1049l"u8);
    Expect(Terminal.Text(vt.At(0)) == "Xb");
    vt.Feed("\x1b[3;1HA\r\nB\r\nC\r\nD\r\nE\r\nF"u8);
    Expect(vt.EndRow - vt.FirstRow == 5);
    Expect(Terminal.Text(vt.At(vt.EndRow - 1)) == "F");

    using var charset = new Terminal(8, 2, 0, "UTF-8");
    charset.Feed("\x1b)0q\u000eq\u000fq"u8);
    Expect(Terminal.Text(charset.At(0)) == "q─q");
    charset.Feed("\x1b(0q\x1b(Bq"u8);
    Expect(Terminal.Text(charset.At(0)) == "q─q─q");

    using var alternate = new Terminal(8, 3, 2, "UTF-8");
    alternate.Feed("\x1b[2;3H\x1b[31;1m\x1b[?1049h\x1b[32;22mALT\x1b[?1049lX"u8);
    Expect(alternate.CursorX == 3 && alternate.CursorY == 1);
    Expect(alternate.At(1)[2] is { Text: "X", Style: { Foreground: 1, Bold: true } });
    return Task.CompletedTask;
}

Task TerminalSnapshots()
{
    foreach (var (columns, rows) in new[] { (100, 30), (400, 150) })
    {
        using var terminal = new Terminal(columns, rows, rows * 2, "UTF-8");
        var previous = new ReadOnlyMemory<Cell>[rows];
        var current = new ReadOnlyMemory<Cell>[rows];
        terminal.Feed("A"u8);
        terminal.ReadRows(0, previous);
        terminal.Feed("\rZ"u8);
        terminal.ReadRows(0, current);
        Expect(previous[0].Span[0].Text == "A" && current[0].Span[0].Text == "Z" && !previous[0].Equals(current[0]));
        Expect(previous.AsSpan(1).SequenceEqual(current.AsSpan(1)));
        current.CopyTo(previous, 0);
        terminal.Feed("\x1b[1S"u8);
        terminal.ReadRows(terminal.ScreenRow, current);
        Expect(previous.AsSpan(1).SequenceEqual(current.AsSpan(0, rows - 1)));
        terminal.ReadRows(0, current);
        Expect(current[0].Equals(previous[0]));
        terminal.Feed("\x1b[?1049hA\x1b[?1049l"u8);
        terminal.ReadRows(0, current);
        Expect(current[0].Equals(previous[0]));

        byte[] page = Encoding.ASCII.GetBytes($"\x1b[{rows}S");
        terminal.ReadRows(terminal.ScreenRow, current);
        (long Capture, long Total) Measure(ReadOnlySpan<byte> input, bool reuse)
        {
            long capture = 0, total = 0;
            for (int i = 0; i < 100; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                terminal.Feed(input);
                long start = GC.GetAllocatedBytesForCurrentThread();
                if (reuse) terminal.ReadRows(terminal.ScreenRow, current);
                else terminal.Snapshot(terminal.ScreenRow, rows);
                long after = GC.GetAllocatedBytesForCurrentThread();
                capture += after - start;
                total += after - before;
            }
            return (capture / 100, total / 100);
        }
        var idle = Measure([], true);
        var one = Measure("\rZ"u8, true);
        var scroll = Measure("\x1b[1S"u8, true);
        var all = Measure(page, true);
        var original = Measure([], false);
        Expect(idle == (0, 0) && one.Capture < original.Capture / 10);
        Expect(scroll.Capture < original.Capture && all.Capture < original.Capture);
        Console.WriteLine($"Snapshot {columns}×{rows}: copied capture {original.Capture} B/frame, idle capture {idle.Capture} B/frame");
        Console.WriteLine($"Feed and capture combined: unchanged {idle.Total}, one row {one.Total}, scroll one row {scroll.Total}, scroll full screen {all.Total} B/frame");
    }
    return Task.CompletedTask;
}

Task TerminalHistory()
{
    using var terminal = new Terminal(16, 4, 80, "UTF-8");
    for (int i = 0; i < 400; i++)
        terminal.Feed(Encoding.ASCII.GetBytes($"line-{i:D4}\r\n"));
    Expect(terminal.EndRow - terminal.FirstRow == 84);
    Expect(Terminal.Text(terminal.At(terminal.FirstRow)) == "line-0317");
    long retained = terminal.FirstRow + 10;
    string retainedText = Terminal.Text(terminal.At(retained));
    terminal.Feed("line-0400\r\nline-0401\r\n"u8);
    Expect(Terminal.Text(terminal.At(retained)) == retainedText);

    long first = terminal.FirstRow, end = terminal.EndRow;
    string history = terminal.Copy(first, 0, end - 1, 15);
    terminal.Feed("\u001b[?1049h\u001b[?1h\u001b[?2004h\u001b[?25l\u001b[38;2;1"u8);
    terminal.SetEncoding("GB18030");
    Expect(terminal.FirstRow == first && terminal.EndRow == end);
    Expect(terminal.Copy(first, 0, end - 1, 15) == history);
    Expect(!terminal.ApplicationCursor && !terminal.BracketedPaste && terminal.CursorVisible);
    byte[] encoded = TerminalEncoding.Get("GB18030").GetBytes("中文");
    terminal.Feed(encoded.AsSpan(0, 1));
    terminal.Feed(encoded.AsSpan(1));
    Expect(Terminal.Text(terminal.At(end - 1)) == "中文");

    string? reply = null;
    terminal.Reply += value => reply = value;
    terminal.Feed("\u001b[6n"u8);
    Expect(reply == "\u001b[4;5R");
    return Task.CompletedTask;
}

Task Input()
{
    Expect(TerminalInput.Key("Up", true) == "\x1bOA" && TerminalInput.Key("Up", false) == "\x1b[A");
    Expect(TerminalInput.Key("Back", false) == "\x7f" && TerminalInput.Key("Delete", false) == "\x1b[3~");
    Expect(TerminalInput.Ending("CRLF") == "\r\n");
    Expect(TerminalInput.ParseHex(" 00 ff\t1A ").SequenceEqual(new byte[] { 0, 255, 26 }));
    return Throws<FormatException>(() => Task.FromResult(TerminalInput.ParseHex("01 GG")));
}

async Task Native()
{
    var ports = WindowsSerial.Ports();
    Expect(ports.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ports.Length);
    await Throws<ArgumentException>(() => Task.FromResult(WindowsSerial.Open("not-a-com", new())));
    await Throws<Win32Exception>(() => Task.FromResult(WindowsSerial.Open("COM2147483647", new())));
    await Throws<ArgumentException>(() => Task.Run(() => new SerialSettings(DataBits: 8, StopBits: StopBits.OneAndHalf).Validate()));
}

async Task Lifecycle()
{
    await using var session = new Session("UTF-8", 4);
    var blocked = new Blocked();
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(blocked), false);
    await Until(() => session.State == SessionState.Online);
    var send = session.SendAsync(new byte[] { 1 });
    await blocked.WriterEntered.Task;
    var queued = session.SendAsync(new byte[] { 2 });
    await session.StopAsync();
    await Throws<OperationCanceledException>(() => send);
    await Throws<OperationCanceledException>(() => queued);
    Expect(blocked.Disposed && blocked.Writes == 1 && session.State == SessionState.Offline);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(false)), false);
    await Until(() => session.State == SessionState.Online);
    Expect(session.Received == 0);
    await session.SendAsync("fresh"u8.ToArray());
    await Until(() => session.Received == 5);
    session.Locked = true;
    await Throws<InvalidOperationException>(() => session.SendAsync("locked"u8.ToArray()));
}

async Task Reconnect()
{
    var times = new List<long>();
    await using var session = new Session("UTF-8", 4, [TimeSpan.FromMilliseconds(75), TimeSpan.FromMilliseconds(130)]);
    var fails = new Broken();
    await session.StartAsync(_ =>
    {
        times.Add(Stopwatch.GetTimestamp());
        if (times.Count == 1) throw new IOException("Port missing");
        return ValueTask.FromResult<IConnection>(times.Count == 2 ? fails : new DemoConnection(false));
    }, true);
    await Until(() => session.State == SessionState.Retrying && session.Detail.Contains("Port missing"));
    await Until(() => session.State == SessionState.Online && fails.Disposed);
    Expect(times.Count == 3);
    Expect(Stopwatch.GetElapsedTime(times[0], times[1]).TotalMilliseconds >= 65);
    Expect(Stopwatch.GetElapsedTime(times[1], times[2]).TotalMilliseconds >= 115);
    await session.StopAsync();
    await Task.Delay(180);
    Expect(times.Count == 3 && session.State == SessionState.Offline);
}

async Task Automation()
{
    await using var session = new Session("UTF-8", 10);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(false)), false);
    await Until(() => session.State == SessionState.Online);
    await session.ScriptAsync("send 你好\nexpect 你好\nhex 00 c3 a9\nexpect é\nwait 5", "\r\n");
    await session.PasteAsync("ok\r\nok", "\r\n", 10, "ok");
    await Until(() => session.RecentBytes().Bytes.AsSpan().EndsWith("ok\r\nok"u8));
    await Throws<TimeoutException>(() => session.ScriptAsync("expect never", "\r"));
}

async Task Logging()
{
    await using var session = new Session("GB18030", 5);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(false)), false);
    await Until(() => session.State == SessionState.Online);
    string txt = Path.Combine(root, "text.log"), raw = Path.Combine(root, "raw.bin");
    await session.SetLogAsync(txt, false);
    byte[] text = session.Encoding.GetBytes("中文𠀀");
    foreach (byte b in text) await session.SendAsync(new[] { b });
    await Until(() => session.Received == text.Length);
    await session.SetLogAsync(raw, true);
    await session.SendAsync(new byte[] { 0, 1, 255 });
    await Until(() => session.Received == text.Length + 3);
    await session.StopAsync();
    Expect(await System.IO.File.ReadAllTextAsync(txt) == "中文𠀀");
    Expect((await System.IO.File.ReadAllBytesAsync(raw)).SequenceEqual(new byte[] { 0, 1, 255 }));
}

async Task Profiles()
{
    string path = Path.Combine(root, "profiles.json");
    SessionProfile[] profiles = [new("测试", "COM8", new(9600), "GB18030")];
    await ProfileStore.SaveAsync(path, profiles);
    Expect((await ProfileStore.LoadAsync(path))[0].Settings.Baud == 9600);
    byte[] before = await System.IO.File.ReadAllBytesAsync(path);
    using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        try { await ProfileStore.SaveAsync(path, [new("new")]); throw new InvalidOperationException("Expected a failed replacement."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    byte[] after = await System.IO.File.ReadAllBytesAsync(path);
    Expect(before.SequenceEqual(after));
    Expect(!Directory.EnumerateFiles(root, "*.tmp").Any());
}

async Task Exclusive()
{
    await using var session = new Session("UTF-8", 10);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(new DemoConnection(false)), false);
    await Until(() => session.State == SessionState.Online);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cancel = new CancellationTokenSource();
    var pass = session.TransferAsync(async (wire, token) =>
    {
        entered.SetResult();
        await wire.ReadAsync(new byte[1], token);
    }, cancel.Token);
    await entered.Task;
    await Throws<InvalidOperationException>(() => session.SendAsync(new byte[] { 0 }));
    cancel.Cancel();
    await Throws<OperationCanceledException>(() => pass);
    await session.SendAsync("x"u8.ToArray());
    await Until(() => session.Received == 1);
    await session.TransferAsync(async (wire, token) =>
    {
        await wire.WriteAsync("!prompt"u8.ToArray(), token);
        var signature = new byte[1];
        await wire.ReadAsync(signature, token);
        Expect(signature[0] == '!');
    }, default);
    Expect(Terminal.Text(session.Terminal.At(0)) == "xprompt");
}

async Task Xmodem()
{
    foreach (var mode in new[] { ModemProtocol.Xmodem, ModemProtocol.XmodemChecksum })
    {
        byte[] data = [1, 2, 0x1a];
        byte[] result = await RoundTrip(mode, data, strip: false);
        Expect(result.Length == 128 && result.AsSpan(0, data.Length).SequenceEqual(data));
        Expect(result.AsSpan(data.Length).IndexOfAnyExcept((byte)0x1a) < 0);
    }
}

async Task Xmodem1K()
{
    byte[] data = Enumerable.Range(0, 1050).Select(i => (byte)i).ToArray();
    byte[] result = await RoundTrip(ModemProtocol.Xmodem1K, data, strip: true, corrupt: true);
    Expect(result.SequenceEqual(data));
}

async Task Ymodem()
{
    var data = Enumerable.Range(0, 901).Select(i => (byte)(i % 253)).ToArray();
    Expect((await RoundTrip(ModemProtocol.Ymodem, data, false)).SequenceEqual(data));
    Expect((await RoundTrip(ModemProtocol.Ymodem, [], false)).Length == 0);
}

async Task FinalAck()
{
    var input = Channel.CreateUnbounded<byte[]>();
    input.Writer.TryWrite(Frame(new byte[128], 1));
    input.Writer.TryWrite([4, 65, 66]);
    var wire = new TransferWire(input.Reader, (_, _) => ValueTask.CompletedTask);
    string path = File("ack-trailing");
    await new Modem(wire, ModemProtocol.Xmodem, timeout: TimeSpan.FromMilliseconds(100))
        .ReceiveAsync(path, false, (_, _) => Task.FromResult(false), default);
    var trailing = new byte[2];
    await wire.ReadAsync(trailing, default);
    Expect(trailing.AsSpan().SequenceEqual("AB"u8));
    foreach (var mode in new[] { ModemProtocol.Xmodem, ModemProtocol.Ymodem })
    {
        byte[] original = [42];
        // YMODEM's trailing bytes initially resemble the final block, even though they are terminal data.
        byte[] postTransfer = mode == ModemProtocol.Ymodem ? [1, 0, 255, 0, 65, 66] : [65, 66];
        Expect((await RoundTrip(mode, original, strip: true, lostFinalAcks: 2, trailing: postTransfer))
            .SequenceEqual(original));
    }

    var incomplete = Channel.CreateUnbounded<byte[]>();
    byte[] header = new byte[128];
    "empty.bin\0"u8.CopyTo(header);
    "0\0"u8.CopyTo(header.AsSpan(10));
    incomplete.Writer.TryWrite(Frame(header, 0));
    incomplete.Writer.TryWrite([4, 4]);
    incomplete.Writer.TryWrite(Frame(new byte[128], 0));
    incomplete.Writer.TryWrite([1, 0, 255, 0]);
    var partialWire = new TransferWire(incomplete.Reader, (_, _) => ValueTask.CompletedTask);
    await new Modem(partialWire, ModemProtocol.Ymodem, timeout: TimeSpan.FromMilliseconds(40))
        .ReceiveAsync(File("partial-final"), false, (_, _) => Task.FromResult(false), default);
    var preserved = new byte[4];
    using var deadline = new CancellationTokenSource(500);
    await partialWire.ReadAsync(preserved, deadline.Token);
    Expect(preserved.SequenceEqual(new byte[] { 1, 0, 255, 0 }));
}

async Task<byte[]> RoundTrip(ModemProtocol mode, byte[] data, bool strip, bool corrupt = false,
    int lostFinalAcks = 0, byte[]? trailing = null)
{
    var dirs = (File("send"), File("receive"));
    await System.IO.File.WriteAllBytesAsync(dirs.Item1, data);
    var (sender, receiver) = Pair(mode, corrupt, lostFinalAcks);
    using var token = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    await Task.WhenAll(Send(),
        new Modem(receiver, mode, timeout: TimeSpan.FromMilliseconds(150)).ReceiveAsync(dirs.Item2, strip, (_, _) => Task.FromResult(false), token.Token));
    if (trailing is not null)
    {
        var restored = new byte[trailing.Length];
        await receiver.ReadAsync(restored, token.Token);
        Expect(restored.SequenceEqual(trailing));
    }
    return await System.IO.File.ReadAllBytesAsync(dirs.Item2);

    async Task Send()
    {
        await new Modem(sender, mode, timeout: TimeSpan.FromMilliseconds(150)).SendAsync(dirs.Item1, token.Token);
        if (trailing is not null) await sender.WriteAsync(trailing, token.Token);
    }
}

async Task BadLength()
{
    string path = File("existing");
    await System.IO.File.WriteAllTextAsync(path, "original");
    var queue = Channel.CreateUnbounded<byte[]>();
    byte[] header = new byte[128];
    "sender.bin\0"u8.CopyTo(header);
    "99\0"u8.CopyTo(header.AsSpan(11));
    queue.Writer.TryWrite(Frame(header, 0));
    queue.Writer.TryWrite([4]);
    int confirms = 0;
    var modem = new Modem(new TransferWire(queue.Reader, (_, _) => ValueTask.CompletedTask), ModemProtocol.Ymodem,
        timeout: TimeSpan.FromMilliseconds(20));
    await Throws<InvalidDataException>(() => modem.ReceiveAsync(path, false, (_, _) => { confirms++; return Task.FromResult(true); }, default));
    Expect(await System.IO.File.ReadAllTextAsync(path) == "original" && confirms == 0);
}

async Task Overwrite()
{
    string path = File("existing");
    await System.IO.File.WriteAllTextAsync(path, "original");
    for (int i = 0; i < 2; i++)
    {
        var input = Channel.CreateUnbounded<byte[]>();
        input.Writer.TryWrite(Frame(new byte[128], 1));
        input.Writer.TryWrite([4]);
        var wire = new TransferWire(input.Reader, (_, _) => ValueTask.CompletedTask);
        var transfer = new Modem(wire, ModemProtocol.Xmodem, timeout: TimeSpan.FromMilliseconds(50)).ReceiveAsync(path, false, (destination, _) =>
        {
            Expect(destination == path);
            return Task.FromResult(i == 1);
        }, default);
        if (i == 0)
        {
            await Throws<OperationCanceledException>(() => transfer);
            Expect(await System.IO.File.ReadAllTextAsync(path) == "original");
        }
        else
        {
            await transfer;
            Expect((await System.IO.File.ReadAllBytesAsync(path)).Length == 128);
        }
    }
}

async Task FailedReceive()
{
    string path = File("existing");
    await System.IO.File.WriteAllTextAsync(path, "original");
    string another = Path.Combine(root, ".lumen-unrelated.part");
    await System.IO.File.WriteAllTextAsync(another, "untouched");
    foreach (bool cancel in new[] { false, true })
    {
        var input = Channel.CreateUnbounded<byte[]>();
        input.Writer.TryWrite(Frame(new byte[128], 1));
        var wire = new TransferWire(input.Reader, (_, _) => ValueTask.CompletedTask);
        var modem = new Modem(wire, ModemProtocol.Xmodem, timeout: TimeSpan.FromMilliseconds(20));
        using var token = new CancellationTokenSource();
        if (cancel) token.CancelAfter(45);
        var transfer = modem.ReceiveAsync(path, false, (_, _) => throw new Exception("Premature overwrite"), token.Token);
        if (cancel) await Throws<OperationCanceledException>(() => transfer);
        else await Throws<IOException>(() => transfer);
        Expect(await System.IO.File.ReadAllTextAsync(path) == "original");
        Expect(Directory.GetFiles(root, "*.part").SequenceEqual(new[] { another }));
    }
    System.IO.File.Delete(another);
}

static (TransferWire First, TransferWire Second) Pair(ModemProtocol mode, bool corrupt, int lostFinalAcks)
{
    var a = Channel.CreateUnbounded<byte[]>();
    var b = Channel.CreateUnbounded<byte[]>();
    bool flipped = false;
    int ending = 0;
    ValueTask Write(Channel<byte[]> to, ReadOnlyMemory<byte> bytes, CancellationToken token, bool sender)
    {
        token.ThrowIfCancellationRequested();
        var copy = bytes.ToArray();
        if (sender && (mode == ModemProtocol.Ymodem
            ? copy.Length == 133 && copy[0] == 1 && copy[1] == 0 && copy.AsSpan(3).IndexOfAnyExcept((byte)0) < 0
            : copy is [4]))
            Volatile.Write(ref ending, 1);
        if (!sender && lostFinalAcks > 0 && Volatile.Read(ref ending) != 0 && copy is [6])
        {
            lostFinalAcks--;
            return ValueTask.CompletedTask;
        }
        if (corrupt && sender && !flipped && copy.Length > 100)
        {
            copy[17] ^= 1;
            flipped = true;
        }
        for (int i = 0; i < copy.Length; i += 17)
            to.Writer.TryWrite(copy.AsSpan(i, Math.Min(17, copy.Length - i)).ToArray());
        return ValueTask.CompletedTask;
    }
    return (new(a.Reader, (bytes, token) => Write(b, bytes, token, true)),
        new(b.Reader, (bytes, token) => Write(a, bytes, token, false)));
}

static byte[] Frame(byte[] data, byte index)
{
    byte[] frame = new byte[data.Length + 5];
    frame[0] = 1; frame[1] = index; frame[2] = (byte)~index;
    data.CopyTo(frame, 3);
    int crc = Modem.Check(data, true);
    frame[^2] = (byte)(crc >> 8); frame[^1] = (byte)crc;
    return frame;
}

string File(string prefix) => Path.Combine(root, prefix + "-" + Guid.NewGuid().ToString("N"));
static void Expect(bool condition) { if (!condition) throw new InvalidOperationException("Assertion failed."); }
static async Task Throws<T>(Func<Task> operation) where T : Exception
{
    try { await operation(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
static async Task Until(Func<bool> match)
{
    using var timeout = new CancellationTokenSource(2500);
    while (!match()) await Task.Delay(2, timeout.Token);
}

async Task AutomationReplies()
{
    await using var session = new Session("UTF-8", 10);
    var peer = new DeviceStatusPeer();
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(peer), false);
    await Until(() => session.State == SessionState.Online);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    await session.ScriptAsync("send probe\nexpect ready", "\r\n", deadline.Token);
    await session.PasteAsync("probe\r\nprobe", "\r\n", 0, "ready", deadline.Token);
    Expect(peer.Replies == 3);

    session.Locked = true;
    long previous = session.Revision;
    peer.RequestStatus();
    await Until(() => session.Revision > previous);
    session.Locked = false;
    await session.TransferAsync(async (wire, token) =>
    {
        peer.RequestStatus();
        var bytes = new byte[4];
        await wire.ReadAsync(bytes, token);
        Expect(bytes.AsSpan().SequenceEqual("\x1b[5n"u8));
    }, deadline.Token);
    // Flush the reply queue via an eligible request. There must be no replies from the locked or transfer cases.
    peer.RequestStatus();
    await Until(() => peer.Replies >= 4);
    await session.StopAsync();
    Expect(peer.Replies == 4);
}

async Task ReplyWriteFailure()
{
    await using var session = new Session("UTF-8", 10);
    var peer = new DeviceStatusPeer(failFirstReply: true);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(peer), false);
    await Until(() => session.State == SessionState.Online);
    peer.RequestStatus();
    await Until(() => session.LogError?.Contains("Temporary write failure", StringComparison.Ordinal) == true);
    await session.SendAsync("ordinary input"u8.ToArray());
    peer.RequestStatus();
    await Until(() => peer.Replies == 1);
    Expect(session.State == SessionState.Online);
}

async Task InvalidSavedProfiles()
{
    string path = File("invalid-profiles");
    string damaged = JsonSerializer.Serialize(new[]
    {
        new SessionProfile("valid"), new SessionProfile("broken", Highlights: [new("[", "#FFFFFF")])
    });
    await System.IO.File.WriteAllTextAsync(path, damaged);
    await Throws<ProfileReadException>(() => ProfileStore.LoadSavedAsync(path));
    await Throws<ProfileReadException>(() => ProfileStore.UpdateAsync(path, _ => throw new Exception("Edit was called.")));
    Expect(await System.IO.File.ReadAllTextAsync(path) == damaged);
}

async Task DuplicateProfiles()
{
    string path = File("duplicate-profiles");
    await ProfileStore.SaveAsync(path, [new("Original", Id: Guid.NewGuid())]);
    byte[] before = await System.IO.File.ReadAllBytesAsync(path);
    var original = (await ProfileStore.LoadAsync(path)).Single();
    SessionProfile[] duplicates =
    [
        original with { Name = "Different name" },
        original with { Name = "original", Id = Guid.NewGuid() }
    ];
    foreach (var duplicate in duplicates)
    {
        await Throws<InvalidDataException>(() => ProfileStore.SaveAsync(path, [original, duplicate]));
        Expect((await System.IO.File.ReadAllBytesAsync(path)).SequenceEqual(before));
        await Throws<InvalidDataException>(() => ProfileStore.UpdateAsync(path, items => [..items, duplicate]));
        Expect((await System.IO.File.ReadAllBytesAsync(path)).SequenceEqual(before));
    }
}

async Task ConcurrentProfiles()
{
    string path = File("concurrent-profiles");
    await System.IO.File.WriteAllTextAsync(path, """[{"Name":"before"}]""");
    var legacyA = (await ProfileStore.LoadSavedAsync(path)).Single();
    var legacyB = (await ProfileStore.LoadSavedAsync(path)).Single();
    Expect(legacyA.Id != Guid.Empty && legacyA.Id == legacyB.Id);
    using var first = StartChild("--profile-add", path, "from instance one");
    using var second = StartChild("--profile-add", path, "from instance two");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    await Task.WhenAll(first.WaitForExitAsync(deadline.Token), second.WaitForExitAsync(deadline.Token));
    Expect(first.ExitCode == 0 && second.ExitCode == 0);
    var saved = await ProfileStore.LoadSavedAsync(path);
    Expect(saved.Length == 3 && saved.Any(item => item.Id == legacyA.Id) &&
        saved.Any(item => item.Name == "from instance one") && saved.Any(item => item.Name == "from instance two"));
}

static Process StartChild(params string[] arguments)
{
    string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test host path missing.");
    var start = new ProcessStartInfo(processPath) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    return Process.Start(start) ?? throw new InvalidOperationException("Could not start the child process.");
}

static SshHostKey TestHostKey(string host) => new("ssh-ed25519", "SHA256:fixture-" + host);

async Task ConcurrentHostKeys()
{
    string path = File("concurrent-host-keys");
    var keys = new HostKeys(path);
    var retired = new SshEndpoint("retired.example", 22, "tester");
    await keys.VerifyAsync(retired, TestHostKey(retired.Host), (_, _) => Task.FromResult(true), default);

    string[] hosts = ["first.example", "second.example", retired.Host];
    string[] ready = hosts.Select(_ => File("host-key-ready")).ToArray();
    using var held = new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    using var first = StartChild("--host-key-edit", path, hosts[0], "add", ready[0]);
    using var second = StartChild("--host-key-edit", path, hosts[1], "add", ready[1]);
    using var forget = StartChild("--host-key-edit", path, hosts[2], "forget", ready[2]);
    await Until(() => ready.All(System.IO.File.Exists));
    await Task.Delay(250);
    Expect(!first.HasExited && !second.HasExited && !forget.HasExited);
    held.Dispose();

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    await Task.WhenAll(first.WaitForExitAsync(deadline.Token), second.WaitForExitAsync(deadline.Token),
        forget.WaitForExitAsync(deadline.Token));
    Expect(first.ExitCode == 0 && second.ExitCode == 0 && forget.ExitCode == 0);
    foreach (string host in hosts[..2])
        await keys.VerifyAsync(new(host, 22, "tester"), TestHostKey(host),
            (_, _) => throw new Exception("A saved key was lost."), default);
    bool asked = false;
    await Throws<IOException>(() => keys.VerifyAsync(retired, TestHostKey(retired.Host), (_, _) =>
    {
        asked = true;
        return Task.FromResult(false);
    }, default));
    Expect(asked);
}

async Task SshSettings()
{
    var endpoint = SshEndpoint.Parse("ssh -p 2202 user@[2001:db8::1]");
    Expect(endpoint == new SshEndpoint("2001:db8::1", 2202, "user"));
    await Throws<FormatException>(() => Task.FromResult(SshEndpoint.Parse("ssh -p 99999 user@host")));
    await Throws<FormatException>(() => Task.FromResult(SshEndpoint.Parse("ssh host")));
    string profile = Path.Combine(root, "ssh-profile.json");
    await ProfileStore.SaveAsync(profile, [new("SSH profile", Ssh: endpoint)]);
    Expect((await ProfileStore.LoadAsync(profile))[0].Ssh == endpoint);
    var key = new SshHostKey("ssh-ed25519", "SHA256:trusted-test");
    var changed = key with { Fingerprint = "SHA256:different-test" };
    string path = Path.Combine(root, "test-ssh-keys.json");
    var keys = new HostKeys(path);
    await Throws<IOException>(() => keys.VerifyAsync(endpoint, key, (_, _) => Task.FromResult(false), default));
    Expect(!System.IO.File.Exists(path));
    await keys.VerifyAsync(endpoint, key, (_, _) => Task.FromResult(true), default);
    await new HostKeys(path).VerifyAsync(endpoint, key, (_, _) => throw new Exception("Trusted key must not ask again."), default);
    await Throws<IOException>(() => keys.VerifyAsync(endpoint, changed,
        (_, _) => throw new Exception("Changed key must not ask for blind approval."), default));
    await keys.ForgetAsync(endpoint);
    await keys.VerifyAsync(endpoint, changed, (_, _) => Task.FromResult(true), default);
}

async Task Pty()
{
    await using var session = new Session("UTF-8", 20);
    session.ResizeTerminal(90, 24);
    var first = new PtyProbe();
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(first), false);
    await Until(() => first.Size.Reader.TryPeek(out _));
    Expect(await first.Size.Reader.ReadAsync() == new TerminalSize(90, 24));
    session.ResizeTerminal(120, 35);
    Expect(await first.Size.Reader.ReadAsync() == new TerminalSize(120, 35));
    await session.StopAsync();
    var second = new PtyProbe();
    session.ResizeTerminal(95, 23);
    await session.StartAsync(_ => ValueTask.FromResult<IConnection>(second), false);
    Expect(await second.Size.Reader.ReadAsync() == new TerminalSize(95, 23));
    Expect(!first.Size.Reader.TryRead(out _));
}

sealed class PtyProbe : IPtyConnection, IConnection
{
    public Channel<TerminalSize> Size { get; } = Channel.CreateUnbounded<TerminalSize>();
    public ValueTask ResizeAsync(TerminalSize size, CancellationToken token) => Size.Writer.WriteAsync(size, token);
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    { await Task.Delay(Timeout.Infinite, token); return 0; }
    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() { Size.Writer.TryComplete(); return ValueTask.CompletedTask; }
}

sealed class DeviceStatusPeer(bool failFirstReply = false) : IConnection
{
    private readonly Channel<byte[]> input = Channel.CreateUnbounded<byte[]>();
    private int replies;
    private bool failReply = failFirstReply;
    public int Replies => Volatile.Read(ref replies);

    public void RequestStatus() => input.Writer.TryWrite("\x1b[5n"u8.ToArray());

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        byte[] bytes = await input.Reader.ReadAsync(token);
        bytes.CopyTo(buffer);
        return bytes.Length;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Span.SequenceEqual("\x1b[0n"u8))
        {
            if (failReply)
            {
                failReply = false;
                throw new IOException("Temporary write failure.");
            }
            Interlocked.Increment(ref replies);
            input.Writer.TryWrite("ready"u8.ToArray());
        }
        else if (bytes.Span.StartsWith("probe"u8)) RequestStatus();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        input.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

sealed class Blocked : IConnection
{
    public bool Disposed;
    public int Writes;
    public TaskCompletionSource WriterEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    { await Task.Delay(Timeout.Infinite, token); return 0; }
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    { Writes++; WriterEntered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}

sealed class Broken : IConnection
{
    public bool Disposed;
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) =>
        ValueTask.FromException<int>(new IOException("USB unplugged"));
    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}
