using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace Lumen.Services;

public sealed class LogService : IDisposable
{
    private static readonly ConcurrentDictionary<int, Task> Pending = new();
    private static int _pendingId;

    private const int QueueCapacity = 8192;
    private const int FlushThresholdChars = 8192;
    private const int MaxSessionNameChars = 60;

    private readonly object _gate = new();
    private LogSession? _session;

    private enum StripState
    {
        Text,
        Escape,
        Csi,
        Osc,
        OscEscape,
        Dcs,
        DcsEscape
    }

    private enum EntryKind
    {
        Receive,
        Transmit,
        Flush,
        Note,
        Stop
    }

    private readonly record struct LogEntry(EntryKind Kind, string Text = "", bool Raw = false);

    /// <summary>
    /// One log file and the worker that writes it. All mutable writer state lives
    /// here so a stopping worker can never close the writer of a later session.
    /// </summary>
    private sealed class LogSession
    {
        public required Channel<LogEntry> Queue { get; init; }
        public required StreamWriter Writer { get; init; }
        public required string FilePath { get; init; }
        public required bool Timestamp { get; init; }
        public required bool Raw { get; init; }

        public bool AtLineStart = true;
        public bool SkipLineFeed;
        public StripState Strip = StripState.Text;
        public int PendingChars;
        public int Dropped;
        public volatile bool Failed;
        public Task Worker = Task.CompletedTask;
    }

    /// <summary>Raised when the writer fails (disk full, file deleted, ...).</summary>
    public event Action<string>? Faulted;

    public string? FilePath
    {
        get { lock (_gate) return _session?.FilePath; }
    }

    public bool IsActive
    {
        get { lock (_gate) return _session is { Failed: false }; }
    }

    public bool TimestampEnabled
    {
        get { lock (_gate) return _session?.Timestamp ?? false; }
    }

    /// <summary>When true, escape sequences and control characters are logged verbatim.</summary>
    public bool RawEnabled
    {
        get { lock (_gate) return _session?.Raw ?? false; }
    }

    public static string BuildFilePath(string root, string sessionName)
    {
        Directory.CreateDirectory(root);
        var safe = Sanitize(sessionName);
        var name = $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.log";
        var path = Path.Combine(root, name);
        int n = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(root, $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}_{n++}.log");
        }
        return path;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(name.Length, MaxSessionNameChars));
        foreach (var ch in name)
        {
            if (sb.Length >= MaxSessionNameChars) break;
            sb.Append(invalid.Contains(ch) || ch == ' ' ? '_' : ch);
        }
        var value = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(value) ? "session" : value;
    }

    public void Start(string path, bool timestamp, Encoding encoding, bool raw = false)
    {
        Stop();
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");

        var queue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // Wait keeps TryWrite non-blocking but honest: a full queue reports
            // back so Write can count what it drops instead of losing it silently.
            FullMode = BoundedChannelFullMode.Wait
        });

        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var writer = new StreamWriter(stream, encoding) { AutoFlush = false };
        var session = new LogSession
        {
            Queue = queue,
            Writer = writer,
            FilePath = path,
            Timestamp = timestamp,
            Raw = raw
        };

        try
        {
            if (timestamp)
            {
                writer.Write($"{FullStamp()} 会话开始{Environment.NewLine}");
            }
        }
        catch (Exception ex)
        {
            // Do not leave a half-started session behind: no worker, no file.
            App.LogError("log start", ex);
            try
            {
                writer.Dispose();
            }
            catch
            {
                // ignore
            }
            throw;
        }

        lock (_gate) _session = session;
        session.Worker = Task.Run(() => ProcessAsync(session));
    }

    public void Write(string text)
    {
        if (text.Length == 0) return;
        LogSession? session;
        lock (_gate) session = _session;
        if (session is null) return;
        Enqueue(session, new LogEntry(EntryKind.Receive, text, session.Raw));
    }

    public void WriteTx(string command)
    {
        command = command.TrimEnd('\r', '\n');
        if (command.Length == 0) return;
        LogSession? session;
        lock (_gate) session = _session;
        if (session is null) return;
        Enqueue(session, new LogEntry(EntryKind.Transmit, command));
    }

    public void Flush()
    {
        LogSession? session;
        lock (_gate) session = _session;
        if (session is null) return;
        Enqueue(session, new LogEntry(EntryKind.Flush));
    }

    private static void Enqueue(LogSession session, LogEntry entry)
    {
        if (session.Failed) return;
        if (session.Queue.Writer.TryWrite(entry))
        {
            int dropped = Interlocked.Exchange(ref session.Dropped, 0);
            if (dropped > 0)
            {
                // Leave a visible trace in the file instead of a silent gap.
                session.Queue.Writer.TryWrite(new LogEntry(EntryKind.Note, $"[已丢弃 {dropped} 条日志]"));
            }
            return;
        }
        Interlocked.Increment(ref session.Dropped);
    }

    public void Stop()
    {
        try
        {
            StopAsync().Wait(1500);
        }
        catch
        {
            // best effort
        }
    }

    public Task StopAsync()
    {
        LogSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
        }

        if (session is null) return Task.CompletedTask;

        session.Queue.Writer.TryWrite(new LogEntry(EntryKind.Stop));
        session.Queue.Writer.TryComplete();
        int id = Interlocked.Increment(ref _pendingId);
        Pending[id] = session.Worker;
        return session.Worker.ContinueWith(
            _ => Pending.TryRemove(id, out Task? _),
            TaskScheduler.Default);
    }

    public static void WaitForPending(int milliseconds)
    {
        try
        {
            Task.WaitAll(Pending.Values.ToArray(), milliseconds);
        }
        catch
        {
            // best effort
        }
    }

    private async Task ProcessAsync(LogSession session)
    {
        try
        {
            await foreach (var entry in session.Queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                switch (entry.Kind)
                {
                    case EntryKind.Receive:
                        WriteRaw(session, entry.Text, entry.Raw);
                        break;
                    case EntryKind.Transmit:
                        WriteTxCore(session, entry.Text);
                        break;
                    case EntryKind.Flush:
                        FlushCore(session);
                        break;
                    case EntryKind.Note:
                        WriteVerbatim(session, entry.Text + Environment.NewLine);
                        FlushCore(session);
                        break;
                    case EntryKind.Stop:
                        FlushCore(session);
                        WriteEnd(session);
                        return;
                }
            }
        }
        catch (Exception ex)
        {
            App.LogError("log writer", ex);
            session.Failed = true;
            RaiseFaulted($"日志写入失败：{ex.Message}");
        }
        finally
        {
            try
            {
                session.Writer.Dispose();
            }
            catch
            {
                // ignore
            }

            // Only drop our own registration; a newer session may already be live.
            lock (_gate)
            {
                if (ReferenceEquals(_session, session)) _session = null;
            }
        }
    }

    private void RaiseFaulted(string message)
    {
        try
        {
            Faulted?.Invoke(message);
        }
        catch (Exception ex)
        {
            App.LogError("log faulted handler", ex);
        }
    }

    private static string ShortStamp() => $"[{DateTime.Now:HH:mm:ss}] ";
    private static string FullStamp() => $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]";

    private static void WriteRaw(LogSession session, string text, bool raw)
    {
        if (raw)
        {
            WriteVerbatim(session, text);
            session.PendingChars += text.Length;
            if (session.PendingChars >= FlushThresholdChars) FlushCore(session);
            return;
        }

        int index = 0;
        while (index < text.Length)
        {
            if (session.Strip != StripState.Text)
            {
                ConsumeEscape(session, text[index]);
                index++;
                continue;
            }

            int escape = text.IndexOf('\x1b', index);
            int end = escape < 0 ? text.Length : escape;
            WriteVisible(session, text.AsSpan(index, end - index));
            if (escape < 0) break;

            session.Strip = StripState.Escape;
            index = end + 1;
        }

        session.PendingChars += text.Length;
        if (session.PendingChars >= FlushThresholdChars) FlushCore(session);
    }

    private static void ConsumeEscape(LogSession session, char ch)
    {
        switch (session.Strip)
        {
            case StripState.Escape:
                if (ch == '[') session.Strip = StripState.Csi;
                else if (ch == ']') session.Strip = StripState.Osc;
                else if (ch == 'P') session.Strip = StripState.Dcs;
                else session.Strip = StripState.Text;
                break;

            case StripState.Csi:
                if (ch >= 0x40 && ch <= 0x7e) session.Strip = StripState.Text;
                else if (ch == '\x1b') session.Strip = StripState.Escape;
                break;

            case StripState.Osc:
                if (ch == '\a') session.Strip = StripState.Text;
                else if (ch == '\x1b') session.Strip = StripState.OscEscape;
                break;

            case StripState.OscEscape:
                session.Strip = ch == '\\' ? StripState.Text : StripState.Osc;
                break;

            case StripState.Dcs:
                if (ch == '\x1b') session.Strip = StripState.DcsEscape;
                else if (ch == '\a') session.Strip = StripState.Text;
                break;

            case StripState.DcsEscape:
                session.Strip = ch == '\\' ? StripState.Text : StripState.Dcs;
                break;
        }
    }

    private static void WriteVisible(LogSession session, ReadOnlySpan<char> span)
    {
        if (span.IsEmpty) return;

        bool simple = true;
        foreach (char ch in span)
        {
            if (ch == '\r' || ch == '\n' || (char.IsControl(ch) && ch != '\t'))
            {
                simple = false;
                break;
            }
        }

        if (simple)
        {
            if (session.SkipLineFeed) session.SkipLineFeed = false;
            if (session.AtLineStart)
            {
                if (session.Timestamp) session.Writer.Write(ShortStamp());
                session.AtLineStart = false;
            }
            session.Writer.Write(span);
            return;
        }

        foreach (char ch in span)
        {
            if (ch == '\r')
            {
                session.SkipLineFeed = true;
                continue;
            }

            if (ch == '\n')
            {
                session.Writer.Write('\n');
                session.AtLineStart = true;
                session.SkipLineFeed = false;
                continue;
            }

            if (session.SkipLineFeed) session.SkipLineFeed = false;
            if (char.IsControl(ch) && ch != '\t') continue;

            if (session.AtLineStart)
            {
                if (session.Timestamp) session.Writer.Write(ShortStamp());
                session.AtLineStart = false;
            }
            session.Writer.Write(ch);
        }
    }

    private static void WriteVerbatim(LogSession session, string text)
    {
        foreach (char ch in text)
        {
            if (session.AtLineStart && ch != '\r' && ch != '\n')
            {
                if (session.Timestamp) session.Writer.Write(ShortStamp());
                session.AtLineStart = false;
            }

            session.Writer.Write(ch);

            if (ch == '\n')
            {
                session.AtLineStart = true;
                session.SkipLineFeed = false;
            }
        }
    }

    private static void WriteTxCore(LogSession session, string command)
    {
        if (!session.AtLineStart)
        {
            session.Writer.Write(Environment.NewLine);
            session.AtLineStart = true;
            session.SkipLineFeed = false;
        }
        if (session.Timestamp) session.Writer.Write(ShortStamp());
        session.Writer.Write("[TX] ");
        session.Writer.Write(command);
        session.Writer.Write(Environment.NewLine);
        session.AtLineStart = true;
        session.SkipLineFeed = false;

        session.PendingChars += command.Length + 8;
        if (session.PendingChars >= FlushThresholdChars) FlushCore(session);
    }

    private static void FlushCore(LogSession session)
    {
        try
        {
            session.Writer.Flush();
            session.PendingChars = 0;
        }
        catch (Exception ex)
        {
            App.LogError("log flush", ex);
            session.Failed = true;
        }
    }

    private static void WriteEnd(LogSession session)
    {
        try
        {
            if (session.Timestamp)
            {
                session.Writer.Write($"{FullStamp()} 会话结束{Environment.NewLine}");
            }
            session.Writer.Flush();
        }
        catch (Exception ex)
        {
            App.LogError("log stop", ex);
        }
    }

    public void Dispose() => Stop();
}
