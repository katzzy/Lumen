using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace Lumen.Core;

public enum SessionState { Offline, Connecting, Online, Retrying }

public sealed class Session : IAsyncDisposable
{
    private const int RecentByteLimit = 96 * 1024;
    private readonly string encodingName;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly TimeSpan[] delays;
    private CancellationTokenSource? lifetime;
    private Task? supervisor;
    private Link? active;
    private int locked;
    private volatile SessionState state;
    private volatile string detail = "";
    private long revision;
    private long connectionGeneration;
    private readonly object recentLock = new();
    private readonly Queue<byte[]> recent = new();
    private long received;
    private int recentBytes;
    public Terminal Terminal { get; }
    public SessionState State => state;
    public string Detail => detail;
    public long Revision => Interlocked.Read(ref revision);
    public long ConnectionGeneration => Interlocked.Read(ref connectionGeneration);
    public long Received => Interlocked.Read(ref received);
    public bool Locked
    {
        get => Volatile.Read(ref locked) != 0;
        set
        {
            int next = value ? 1 : 0;
            if (Interlocked.Exchange(ref locked, next) != next) Changed?.Invoke();
        }
    }
    public string? LogError => Volatile.Read(ref active)?.LogError;
    public event Action? Changed;

    public Session(string encoding, int history, TimeSpan[]? delays = null)
    {
        encodingName = encoding;
        Encoding = TerminalEncoding.Get(encoding);
        this.delays = delays ?? [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];
        if (this.delays.Length == 0 || this.delays.Any(delay => delay < TimeSpan.Zero))
            throw new ArgumentException("At least one nonnegative retry delay is required.");
        Terminal = new(100, 30, history, encoding);
        Terminal.Reply += response =>
        {
            if (!Locked) Volatile.Read(ref active)?.Replies.Writer.TryWrite(response);
        };
    }

    public Encoding Encoding { get; }

    public TerminalSize Viewport
    {
        get { lock (Terminal.Sync) return new(Terminal.Columns, Terminal.Rows); }
    }

    public void ResizeTerminal(int columns, int rows)
    {
        Terminal.Resize(columns, rows);
        Volatile.Read(ref active)?.Sizes?.Writer.TryWrite(new(columns, rows));
    }

    public async Task StartAsync(Func<CancellationToken, ValueTask<IConnection>> open, bool reconnect, Action? onStopped = null)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            var source = new CancellationTokenSource();
            lifetime = source;
            SetState(SessionState.Connecting, "");
            supervisor = Task.Run(async () =>
            {
                try { await RunAsync(open, reconnect, source.Token).ConfigureAwait(false); }
                finally { onStopped?.Invoke(); }
            });
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (lifetime is null) return;
        await lifetime.CancelAsync().ConfigureAwait(false);
        await supervisor!.ConfigureAwait(false);
        lifetime.Dispose();
        lifetime = null;
    }

    private async Task RunAsync(Func<CancellationToken, ValueTask<IConnection>> open, bool reconnect, CancellationToken token)
    {
        int attempt = 0;
        string error = "";
        try
        {
            while (!token.IsCancellationRequested)
            {
                long onlineSince = 0;
                SetState(SessionState.Connecting, "");
                try
                {
                    await using var connection = await open(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    using var link = new Link(connection, Encoding, token);
                    Terminal.SetEncoding(encodingName);
                    Interlocked.Increment(ref connectionGeneration);
                    Volatile.Write(ref active, link);
                    onlineSince = Stopwatch.GetTimestamp();
                    error = "";
                    SetState(SessionState.Online, "");
                    var replies = ReplyLoopAsync(link);
                    var sizes = connection is IPtyConnection pty ? ResizeLoopAsync(link, pty) : Task.CompletedTask;
                    try { await ReadLoopAsync(link).ConfigureAwait(false); }
                    finally
                    {
                        Volatile.Write(ref active, null);
                        await link.Cancellation.CancelAsync().ConfigureAwait(false);
                        link.Replies.Writer.TryComplete();
                        link.Sizes?.Writer.TryComplete();
                        await Task.WhenAll(replies, sizes).ConfigureAwait(false);
                        await link.Writer.WaitAsync().ConfigureAwait(false);
                        try { await link.CloseLogAsync().ConfigureAwait(false); }
                        catch (Exception ex) { error = "Could not close log: " + ex.Message; }
                        finally { link.Writer.Release(); }
                    }
                    if (error.Length == 0) error = "Connection closed.";
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    error = ex.Message;
                }
                if (!reconnect || token.IsCancellationRequested) break;
                if (onlineSince != 0 && Stopwatch.GetElapsedTime(onlineSince) >= TimeSpan.FromSeconds(10)) attempt = 0;
                var delay = delays[Math.Min(attempt++, delays.Length - 1)];
                SetState(SessionState.Retrying, $"{error}  Retry in {delay.TotalSeconds:g}s.");
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { error = ""; }
        finally { SetState(SessionState.Offline, error); }
    }

    private async Task ResizeLoopAsync(Link link, IPtyConnection pty)
    {
        try
        {
            var sizes = link.Sizes!;
            sizes.Writer.TryWrite(Viewport);
            TerminalSize previous = default;
            await foreach (var size in sizes.Reader.ReadAllAsync(link.Token).ConfigureAwait(false))
            {
                if (size == previous) continue;
                await pty.ResizeAsync(size, link.Token).ConfigureAwait(false);
                previous = size;
            }
        }
        catch (Exception ex) when (!link.Token.IsCancellationRequested)
        {
            link.LogError = "Terminal resize failed: " + ex.Message;
            Changed?.Invoke();
        }
        catch (Exception) when (link.Token.IsCancellationRequested) { }
    }

    private async Task ReadLoopAsync(Link link)
    {
        var buffer = new byte[4096];
        while (true)
        {
            int length = await link.Connection.ReadAsync(buffer, link.Token).ConfigureAwait(false);
            if (length == 0) return;
            link.Token.ThrowIfCancellationRequested();
            var bytes = buffer.AsMemory(0, length);
            try { await link.LogAsync(bytes).ConfigureAwait(false); }
            catch (Exception ex) when (!link.Token.IsCancellationRequested) { link.LogError = ex.Message; }
            byte[] copy = bytes.ToArray();
            lock (recentLock)
            {
                recent.Enqueue(copy);
                Interlocked.Add(ref received, length);
                recentBytes += length;
                while (recentBytes > RecentByteLimit) recentBytes -= recent.Dequeue().Length;
            }
            Channel<byte[]>? transfer;
            lock (link.Routing)
            {
                transfer = link.Transfer;
                if (transfer is null) ObserveTerminal(link, copy);
                else if (transfer.Writer.TryWrite(copy)) transfer = null;
            }
            if (transfer is not null)
            {
                try { await transfer.Writer.WriteAsync(copy, link.Token).ConfigureAwait(false); }
                catch (ChannelClosedException)
                {
                    lock (link.Routing)
                        if (link.Transfer is null && !link.Token.IsCancellationRequested)
                            ObserveTerminal(link, copy);
                }
            }
            PublishRevision();
        }
    }

    private void ObserveTerminal(Link link, ReadOnlyMemory<byte> bytes)
    {
        Terminal.Feed(bytes.Span);
        link.Echo.Observe(bytes.Span);
    }

    private async Task ReplyLoopAsync(Link link)
    {
        try
        {
            await foreach (string reply in link.Replies.Reader.ReadAllAsync(link.Token).ConfigureAwait(false))
            {
                if (Locked || link.Transfer is not null) continue;
                await link.WireWriter.WaitAsync(link.Token).ConfigureAwait(false);
                try
                {
                    if (!Locked && link.Transfer is null)
                        await link.Connection.WriteAsync(Encoding.GetBytes(reply), link.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    link.Token.ThrowIfCancellationRequested();
                    link.LogError = "Terminal reply: " + ex.Message;
                    PublishRevision();
                }
                finally { link.WireWriter.Release(); }
            }
        }
        catch (OperationCanceledException) when (link.Token.IsCancellationRequested) { }
    }

    public (long Offset, byte[] Bytes) RecentBytes()
    {
        lock (recentLock)
        {
            var result = new byte[recentBytes];
            int index = 0;
            foreach (var item in recent)
            {
                item.CopyTo(result, index);
                index += item.Length;
            }
            return (received - recentBytes, result);
        }
    }

    public bool ContainsRecentRange(long start, long end)
    {
        lock (recentLock)
            return start < end && start >= received - recentBytes && end <= received;
    }

    public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default) =>
        WithWriterAsync((link, cancellation) => link.Connection.WriteAsync(bytes, cancellation).AsTask(), token);

    public Task PasteAsync(string text, string newline, int delay, string echo, CancellationToken token = default) =>
        WithWriterAsync(async (link, cancellation) =>
        {
            bool bracketed;
            lock (Terminal.Sync) bracketed = Terminal.BracketedPaste;
            var parts = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (bracketed) await link.WriteAsync(Encoding.GetBytes("\x1b[200~"), cancellation).ConfigureAwait(false);
            try
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    if (Locked) throw new InvalidOperationException("Session was locked during paste.");
                    bool more = i < parts.Length - 1;
                    string part = more ? parts[i] + newline : parts[i];
                    if (part.Length != 0)
                        await SendExpectAsync(link, part, echo, cancellation).ConfigureAwait(false);
                    if (more && delay > 0) await Task.Delay(delay, cancellation).ConfigureAwait(false);
                }
            }
            finally
            {
                if (bracketed && !link.Token.IsCancellationRequested)
                    await link.WriteAsync(Encoding.GetBytes("\x1b[201~"), link.Token).ConfigureAwait(false);
            }
        }, token, background: true, allowReplies: true);

    public Task ScriptAsync(string script, string newline, CancellationToken token = default) =>
        WithWriterAsync(async (link, cancellation) =>
        {
            var steps = script.Split('\n').Select(x => x.TrimEnd('\r')).Where(x =>
                !string.IsNullOrWhiteSpace(x) && !x.TrimStart().StartsWith('#')).Select(line =>
            {
                int space = line.IndexOf(' ');
                string op = space < 0 ? line : line[..space];
                string arg = space < 0 ? "" : line[(space + 1)..];
                byte[] bytes = op switch
                {
                    "send" => Encoding.GetBytes(arg + newline),
                    "hex" => TerminalInput.ParseHex(arg),
                    "wait" when int.TryParse(arg, out int delay) && delay is >= 0 and <= 60000 => [],
                    "expect" when arg.Length is > 0 and <= 16384 => [],
                    _ => throw new FormatException("Invalid script step: " + line)
                };
                return (op, arg, bytes);
            }).ToArray();
            long mark = link.Echo.Position;
            foreach (var (op, arg, bytes) in steps)
            {
                if (Locked) throw new InvalidOperationException("Session was locked during the script.");
                switch (op)
                {
                    case "expect": mark = await link.Echo.WaitAsync(arg, mark, cancellation).ConfigureAwait(false); break;
                    case "wait": await Task.Delay(int.Parse(arg), cancellation).ConfigureAwait(false); break;
                    default:
                        mark = link.Echo.Position;
                        await link.WriteAsync(bytes, cancellation).ConfigureAwait(false);
                        break;
                }
            }
        }, token, background: true, allowReplies: true);

    private async Task SendExpectAsync(Link link, string data, string expect, CancellationToken token)
    {
        long mark = link.Echo.Position;
        await link.WriteAsync(Encoding.GetBytes(data), token).ConfigureAwait(false);
        if (expect.Length != 0) await link.Echo.WaitAsync(expect, mark, token).ConfigureAwait(false);
    }

    public async Task ControlAsync(Func<IConnection, CancellationToken, Task> action, CancellationToken token = default) =>
        await WithWriterAsync((link, cancellation) => action(link.Connection, cancellation), token, background: true).ConfigureAwait(false);

    public async Task SetLogAsync(string? path, bool raw)
    {
        var link = Volatile.Read(ref active) ?? throw new IOException("Connect a session first.");
        await Task.Run(() => link.SetLogAsync(path, raw), link.Token).ConfigureAwait(false);
        Changed?.Invoke();
    }

    private async Task WithWriterAsync(Func<Link, CancellationToken, Task> action, CancellationToken token,
        bool background = false, bool allowReplies = false)
    {
        if (Locked) throw new InvalidOperationException("Session is locked.");
        var link = Volatile.Read(ref active) ?? throw new IOException("Session is disconnected.");
        if (link.Transfer is not null) throw new InvalidOperationException("A file transfer owns the connection.");
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, link.Token);
        await link.Writer.WaitAsync(combined.Token).ConfigureAwait(false);
        try
        {
            if (!allowReplies) await link.WireWriter.WaitAsync(combined.Token).ConfigureAwait(false);
            try
            {
                combined.Token.ThrowIfCancellationRequested();
                if (Locked) throw new InvalidOperationException("Session is locked.");
                if (background) await Task.Run(() => action(link, combined.Token), combined.Token).ConfigureAwait(false);
                else await action(link, combined.Token).ConfigureAwait(false);
            }
            finally { if (!allowReplies) link.WireWriter.Release(); }
        }
        finally { link.Writer.Release(); }
    }

    public Task TransferAsync(Func<TransferWire, CancellationToken, Task> action, CancellationToken token) =>
        WithWriterAsync(async (link, cancellation) =>
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
            var wire = new TransferWire(channel.Reader, link.Connection.WriteAsync);
            lock (link.Routing) link.Transfer = channel;
            bool completed = false;
            try
            {
                await action(wire, cancellation).ConfigureAwait(false);
                completed = true;
            }
            finally
            {
                lock (link.Routing)
                {
                    channel.Writer.TryComplete();
                    link.Transfer = null;
                    if (completed && !link.Token.IsCancellationRequested)
                        foreach (var trailing in wire.DrainBuffered())
                            ObserveTerminal(link, trailing);
                }
                PublishRevision();
            }
        }, token, background: true);

    private void SetState(SessionState next, string message)
    {
        detail = message;
        state = next;
        PublishRevision();
    }

    private void PublishRevision()
    {
        Interlocked.Increment(ref revision);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        Terminal.Dispose();
    }

    private sealed class Link : IDisposable
    {
        private readonly Encoding encoding;
        public Link(IConnection connection, Encoding encoding, CancellationToken token)
        {
            Connection = connection;
            this.encoding = encoding;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            Token = Cancellation.Token;
            Echo = new(encoding);
            if (connection is IPtyConnection)
                Sizes = Channel.CreateBounded<TerminalSize>(new BoundedChannelOptions(1)
                { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        }
        public IConnection Connection { get; }
        public CancellationTokenSource Cancellation { get; }
        public CancellationToken Token { get; }
        public SemaphoreSlim Writer { get; } = new(1);
        // Writer owns the workflow. WireWriter serializes physical writes while a workflow waits for echo.
        public SemaphoreSlim WireWriter { get; } = new(1);

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            await WireWriter.WaitAsync(token).ConfigureAwait(false);
            try { await Connection.WriteAsync(bytes, token).ConfigureAwait(false); }
            finally { WireWriter.Release(); }
        }
        public EchoMonitor Echo { get; }
        public Channel<string> Replies { get; } = Channel.CreateBounded<string>(16);
        public Channel<TerminalSize>? Sizes { get; }
        public object Routing { get; } = new();
        public volatile Channel<byte[]>? Transfer;
        public volatile string? LogError;
        private readonly SemaphoreSlim logGate = new(1);
        private FileStream? log;
        private Decoder? logDecoder;

        public async Task SetLogAsync(string? path, bool raw)
        {
            // Use the link cancellation source for application-initiated logging changes.
            var cancellation = Token;
            await logGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (log is not null)
                {
                    if (logDecoder is not null)
                    {
                        var chars = new char[4];
                        int count = logDecoder.GetChars([], chars, flush: true);
                        if (count != 0) await log.WriteAsync(Encoding.UTF8.GetBytes(chars.AsSpan(0, count).ToString())).ConfigureAwait(false);
                    }
                    await log.DisposeAsync().ConfigureAwait(false);
                    log = null;
                }
                if (path is not null)
                {
                    log = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 16384, FileOptions.Asynchronous);
                    logDecoder = raw ? null : encoding.GetDecoder();
                }
                LogError = null;
            }
            finally { logGate.Release(); }
        }

        public async Task LogAsync(ReadOnlyMemory<byte> bytes)
        {
            await logGate.WaitAsync(Cancellation.Token).ConfigureAwait(false);
            try
            {
                if (log is null) return;
                if (logDecoder is not null)
                {
                    var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
                    int count = logDecoder.GetChars(bytes.Span, chars, flush: false);
                    bytes = System.Text.Encoding.UTF8.GetBytes(chars.AsSpan(0, count).ToString());
                }
                await log.WriteAsync(bytes, Cancellation.Token).ConfigureAwait(false);
            }
            finally { logGate.Release(); }
        }

        public async Task CloseLogAsync()
        {
            await logGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (log is not null)
                {
                    await using var output = log;
                    log = null;
                    if (logDecoder is not null)
                    {
                        var chars = new char[4];
                        int count = logDecoder.GetChars([], chars, flush: true);
                        if (count != 0) await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(chars.AsSpan(0, count).ToString())).ConfigureAwait(false);
                    }
                }
            }
            finally { logGate.Release(); }
        }

        public void Dispose() => Cancellation.Dispose();
    }

    private sealed class EchoMonitor(Encoding encoding)
    {
        private readonly object sync = new();
        private readonly Decoder decoder = encoding.GetDecoder();
        private readonly StringBuilder text = new(32768);
        private long offset;
        private TaskCompletionSource changed = NewSignal();
        public long Position { get { lock (sync) return offset + text.Length; } }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Observe(ReadOnlySpan<byte> bytes)
        {
            var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
            int count = decoder.GetChars(bytes, chars, flush: false);
            lock (sync)
            {
                text.Append(chars, 0, count);
                if (text.Length > 32768)
                {
                    offset += text.Length - 32768;
                    text.Remove(0, text.Length - 32768);
                }
                changed.TrySetResult();
                changed = NewSignal();
            }
        }

        public async Task<long> WaitAsync(string match, long start, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    Task wait;
                    lock (sync)
                    {
                        int index = text.ToString().IndexOf(match, (int)Math.Clamp(start - offset, 0, text.Length), StringComparison.Ordinal);
                        if (index >= 0) return offset + index + match.Length;
                        wait = changed.Task;
                    }
                    await wait.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("Expected echo was not received: " + match); }
        }
    }
}
