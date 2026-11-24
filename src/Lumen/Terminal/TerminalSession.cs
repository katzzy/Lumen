using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Input;
using Lumen.Models;
using Lumen.Serial;
using Lumen.Services;
using Lumen.Transfer;

namespace Lumen.Terminal;

public sealed class TerminalSession : IDisposable
{
    private readonly SessionProfile _profile;
    private readonly AppSettings _settings;
    private readonly ITerminalTransport _transport;
    private readonly ScreenBuffer _buffer;
    private readonly VtParser _parser;
    private Decoder _decoder;
    private Encoding _encoding;
    private readonly SynchronizationContext _ui;
    private int _updateScheduled;
    private readonly LogService _log = new();
    private readonly StringBuilder _detectBuffer = new();
    private int _detectScannedLength;
    private const int DetectBufferChars = 16384;
    private const int PostConnectDelayMs = 650;
    private const int InitCommandDelayMs = 160;
    private const int AutoPagingDelayMs = 280;
    private const int DetectRescanStep = 256;
    private long _lastPagingCheckAt;
    private const int PagingCheckIntervalMs = 250;
    private VendorProfile? _vendor;
    private bool _vendorDetectionDone;
    private bool _sawNonAscii;
    private bool _pagingSent;
    private bool _disposed;
    private CancellationTokenSource? _pasteCts;
    private TransportTransferChannel? _transferChannel;
    private CancellationTokenSource? _transferCts;
    private readonly object _echoLock = new();
    private readonly StringBuilder _echo = new();
    /// <summary>Serializes decoding, parser state and decoder replacement.</summary>
    private readonly object _feedLock = new();
    private const int EchoBufferChars = 65536;
    private const int EchoTrimChars = 32768;
    private long _echoBaseChars;
    private long _expectCursor;
    private CancellationTokenSource? _scriptCts;
    private int _scriptRunning;
    private volatile bool _inputLocked;
    /// <summary>Test seam: monotonic clock in milliseconds.</summary>
    internal Func<long> Clock { get; set; } = static () => Environment.TickCount64;

    /// <summary>Test seam: poll delay used while waiting for output.</summary>
    internal Func<int, CancellationToken, Task> PollDelay { get; set; } =
        static (milliseconds, token) => Task.Delay(milliseconds, token);

    /// <summary>Device answers produced while parsing; guarded by _buffer.SyncRoot.</summary>
    private readonly List<string> _pendingResponses = new();

    public TerminalSession(SessionProfile profile, ITerminalTransport transport, AppSettings settings)
    {
        _profile = profile.Clone();
        _settings = settings;
        _transport = transport;
        _encoding = EncodingUtil.Resolve(profile.Encoding);
        _decoder = _encoding.GetDecoder();
        var resolvedVendor = VendorCatalog.Find(profile.VendorId);
        _vendor = resolvedVendor.Id == "auto" ? null : resolvedVendor;
        _vendorDetectionDone = _vendor is not null;
        _buffer = new ScreenBuffer(100, 30) { ScrollbackLimit = Math.Max(1000, settings.ScrollbackLines) };
        _parser = new VtParser(_buffer);
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();

        _parser.TitleChanged = title =>
        {
            Title = title;
            _ui.Post(_ =>
            {
                if (!_disposed) TitleChanged?.Invoke();
            }, null);
        };
        _parser.Response = text =>
        {
            // Parsing runs under the buffer lock; queueing here keeps a blocked
            // RTS/CTS write from freezing rendering and GetDisplayLine.
            _pendingResponses.Add(text);
        };

        Automation = new AutomationRuntime
        {
            SendText = text => SendText(text),
            CanProcess = () => !InputLocked,
            // Expect responses must not run regex/write work on the serial read
            // thread; hand delivery to the UI queue when one is available.
            Dispatch = action => _ui.Post(_ => action(), null)
        };
        Automation.Update(_profile.ExpectRules, _profile.HighlightRules);

        _transport.DataReceived += OnDataReceived;
        _transport.Disconnected += OnDisconnected;
        _transport.Reconnected += OnReconnected;
        _log.Faulted += message => InjectSystem(message, true);
    }

    public SessionProfile Profile => _profile;
    public ITerminalTransport Transport => _transport;
    public ScreenBuffer Buffer => _buffer;
    public AutomationRuntime Automation { get; }
    public HexBuffer Hex { get; } = new(1024 * 1024);
    public int BreakDurationMs => _profile.Serial.EffectiveBreakDurationMs;
    public bool IsReconnecting => _transport.IsReconnecting;
    public VendorProfile? Vendor => _vendor;
    public bool IsConnected { get; private set; }
    public bool IsPasting { get; private set; }
    public bool InputLocked
    {
        get => _inputLocked;
        set => _inputLocked = value;
    }
    public bool IsTransferActive => Volatile.Read(ref _transferChannel) is not null;
    public string Title { get; private set; } = "";
    public string? LogPath => _log.FilePath;
    public bool IsLogging => _log.IsActive;
    public DateTime LastActivity { get; private set; } = DateTime.Now;
    public long BytesReceived => _transport.BytesReceived;
    public long BytesSent => _transport.BytesSent;

    public event Action? Updated;
    public event Action? StateChanged;
    public event Action? TitleChanged;
    public event Action<int, int>? PasteProgress;
    public event Action<VendorProfile>? VendorDetected;

    private static readonly char[] InitSeparators = { '\r', '\n' };

    public async Task<bool> ConnectAsync()
    {
        try
        {
            await _transport.OpenAsync().ConfigureAwait(true);
            if (_disposed)
            {
                IsConnected = false;
                return false;
            }

            IsConnected = true;
            ClearEchoBuffer();
            Automation.Reset();
            StateChanged?.Invoke();

            if (_profile.AutoLog && _settings.AutoLog) StartLog();

            var commands = _profile.InitCommands
                .Split(InitSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();

            if (commands.Count > 0)
            {
                await Task.Delay(PostConnectDelayMs);
                foreach (var command in commands)
                {
                    if (_disposed || !IsConnected) break;
                    SendText(command + "\r");
                    await Task.Delay(InitCommandDelayMs);
                }
            }

            if (_profile.ScriptAutoRun && !string.IsNullOrWhiteSpace(_profile.Script))
            {
                _ = RunScriptAsync(null, CancellationToken.None);
            }

            return !_disposed;
        }
        catch (Exception ex)
        {
            if (_disposed) return false;

            // The reconnect worker may have restored the port before this
            // continuation ran; in that case the session is actually online.
            if (_transport.IsOpen)
            {
                IsConnected = true;
                if (_profile.AutoLog && _settings.AutoLog) StartLog();
                InjectSystem($"已连接 {_profile.Serial.PortName}");
                StateChanged?.Invoke();
                return true;
            }

            IsConnected = false;
            InjectSystem($"无法打开 {_profile.Serial.PortName}：{ex.Message}", true);
            StateChanged?.Invoke();
            return false;
        }
    }

    private void OnDataReceived(ReadOnlyMemory<byte> data)
    {
        if (_disposed) return;
        Hex.Append(data.Span);
        var transfer = Volatile.Read(ref _transferChannel);
        if (transfer is not null)
        {
            transfer.Push(data.Span);
            return;
        }
        Feed(data);
    }

    private void Feed(ReadOnlyMemory<byte> data)
    {
        if (_disposed) return;

        // Decoding, parser state and the decoder object itself are all fed from
        // several threads (IO, file transfer, UI reconnect), so they are serialized
        // by one lock instead of relying on the buffer lock alone.
        lock (_feedLock)
        {
            if (_disposed) return;
            try
            {
                var text = DecodeBlock(data.Span);
                if (text.Length == 0) return;
                if (!_sawNonAscii && ContainsNonAscii(text)) _sawNonAscii = true;
                var detected = TryDetectVendor(text);
                _log.Write(text);
                lock (_echoLock)
                {
                    _echo.Append(text);
                    if (_echo.Length > EchoBufferChars)
                    {
                        _echo.Remove(0, EchoTrimChars);
                        _echoBaseChars += EchoTrimChars;
                        if (_expectCursor < _echoBaseChars) _expectCursor = _echoBaseChars;
                    }
                }
                // While read-only, do not let expect rules consume prompts: the
                // response would be dropped and a once-only rule would stay spent.
                if (!InputLocked && Automation.HasExpectRules) Automation.Post(text);

                lock (_buffer.SyncRoot)
                {
                    _parser.Parse(text);
                    LastActivity = DateTime.Now;
                    MaybeAutoPage();
                }

                FlushParserResponses();

                if (detected is not null)
                {
                    _ui.Post(_ =>
                    {
                        if (!_disposed) VendorDetected?.Invoke(detected);
                    }, null);
                }
                PostUpdated();
            }
            catch (Exception ex)
            {
                App.LogError("terminal feed", ex);
            }
        }
    }

    /// <summary>
    /// Decodes one block. The scratch char[] comes from the shared pool: every
    /// received chunk used to allocate one (code review TS-05); the string itself is
    /// still needed because the parser, the echo buffer and the log consume it.
    /// </summary>
    private string DecodeBlock(ReadOnlySpan<byte> data)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(Math.Max(1, _encoding.GetMaxCharCount(data.Length)));
        try
        {
            int count = _decoder.GetChars(data, buffer, flush: false);
            return count > 0 ? new string(buffer, 0, count) : "";
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
    /// <summary>Resets the decoder under the feed lock so no block decodes with a stale encoder.</summary>
    private void ResetDecoder()
    {
        lock (_feedLock)
        {
            _decoder = _encoding.GetDecoder();
        }
    }

    private void PostUpdated()
    {
        if (Interlocked.Exchange(ref _updateScheduled, 1) != 0) return;
        _ui.Post(_ =>
        {
            _updateScheduled = 0;
            if (!_disposed) Updated?.Invoke();
        }, null);
    }

    /// <summary>Plain loop instead of LINQ: this runs for every received chunk.</summary>
    private static bool ContainsNonAscii(string text)
    {
        foreach (char ch in text)
        {
            if (ch > 127) return true;
        }
        return false;
    }

    /// <summary>
    /// Sends the answers the parser produced (DA, DSR, ...) after the buffer lock
    /// is released, so the transport write never blocks the render thread.
    /// </summary>
    private void FlushParserResponses()
    {
        string? responses = null;
        lock (_buffer.SyncRoot)
        {
            if (_pendingResponses.Count > 0)
            {
                responses = string.Concat(_pendingResponses);
                _pendingResponses.Clear();
            }
        }

        if (!string.IsNullOrEmpty(responses)) SendTextCore(responses, logTransmit: false);
    }

    private VendorProfile? TryDetectVendor(string text)
    {
        if (_vendor is not null || _vendorDetectionDone) return null;
        if (_detectBuffer.Length < DetectBufferChars) _detectBuffer.Append(text);

        // Re-running the whole catalog regex set for every 8 KB chunk is wasteful;
        // only rescan once enough new text has collected.
        if (_detectBuffer.Length - _detectScannedLength < DetectRescanStep)
        {
            if (_detectBuffer.Length >= DetectBufferChars) _vendorDetectionDone = true;
            return null;
        }
        _detectScannedLength = _detectBuffer.Length;

        var vendor = VendorCatalog.Detect(_detectBuffer.ToString());
        if (vendor is null)
        {
            if (_detectBuffer.Length >= DetectBufferChars) _vendorDetectionDone = true;
            return null;
        }

        _vendor = vendor;
        _vendorDetectionDone = true;
        _profile.VendorId = vendor.Id;

        if (!_sawNonAscii)
        {
            _encoding = EncodingUtil.Resolve(vendor.Encoding);
            // TryDetectVendor already runs inside Feed's lock.
            _decoder = _encoding.GetDecoder();
            _profile.Encoding = vendor.Encoding;
        }

        return vendor;
    }

    private void MaybeAutoPage()
    {
        if (!_profile.AutoPaging || _vendor is null || _pagingSent || !IsConnected) return;

        var command = _vendor.PagingCommand;
        if (string.IsNullOrWhiteSpace(command)) return;

        if (!string.IsNullOrWhiteSpace(_profile.InitCommands) &&
            _profile.InitCommands.Contains(command, StringComparison.OrdinalIgnoreCase))
        {
            _pagingSent = true;
            return;
        }

        var pattern = _vendor.PromptPattern;
        if (string.IsNullOrWhiteSpace(pattern)) return;

        // GetText plus a regex per chunk is wasteful while the prompt has not had
        // time to appear; checking a few times a second is enough.
        long now = Environment.TickCount64;
        if (now - _lastPagingCheckAt < PagingCheckIntervalMs) return;
        _lastPagingCheckAt = now;

        var line = _buffer.GetScreenLine(_buffer.CursorRow).GetText().Trim();
        if (line.Length == 0) return;

        try
        {
            // The vendor prompt patterns are compile-time constants, so they are
            // safe to cache implicitly here.
            if (!Regex.IsMatch(
                    line,
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)))
            {
                return;
            }
        }
        catch
        {
            return;
        }

        _pagingSent = true;
        _ = SendPagingAsync(command);
    }

    private async Task SendPagingAsync(string command)
    {
        try
        {
            await Task.Delay(AutoPagingDelayMs).ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        if (_disposed || !IsConnected) return;
        SendText(command + "\r");
    }

    private void OnDisconnected(string reason)
    {
        if (_disposed) return;
        _ui.Post(_ => HandleDisconnected(reason), null);
    }

    private void HandleDisconnected(string reason)
    {
        if (_disposed) return;
        if (_transport.IsOpen)
        {
            // A reconnect completed before this queued notification ran.
            if (!IsConnected)
            {
                IsConnected = true;
                if (_profile.AutoLog && _settings.AutoLog) StartLog();
                StateChanged?.Invoke();
            }
            return;
        }
        if (!IsConnected) return;
        IsConnected = false;
        AbortFileTransfer();
        try
        {
            _scriptCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _log.Stop();
        var hint = _profile.AutoReconnect ? "，正在自动重连…" : "";
        InjectSystem($"连接已断开：{reason}{hint}", true);
        StateChanged?.Invoke();
    }

    private void OnReconnected()
    {
        if (_disposed) return;
        _ui.Post(_ => HandleReconnected(), null);
    }

    private void HandleReconnected()
    {
        if (_disposed || IsConnected) return;
        IsConnected = true;
        if (_profile.AutoLog && _settings.AutoLog) StartLog();
        ResetDecoder();
        ClearEchoBuffer();
        Automation.Reset();
        InjectSystem("串口已重新连接");
        StateChanged?.Invoke();

        if (_profile.ScriptAutoRun && !string.IsNullOrWhiteSpace(_profile.Script) && !InputLocked)
        {
            _ = RunScriptAsync(null, CancellationToken.None);
        }
    }

    public void SendText(string text) => SendTextCore(text, logTransmit: true);

    private bool SendTextCore(string text, bool logTransmit)
    {
        if (_disposed || InputLocked || !IsConnected || text.Length == 0) return false;
        try
        {
            var bytes = _encoding.GetBytes(text);
            _transport.Write(bytes);
            if (logTransmit && (text.EndsWith('\r') || text.EndsWith('\n'))) _log.WriteTx(text);
            return true;
        }
        catch (Exception ex)
        {
            // Writes originate on the IO, paste and script threads; the disconnect
            // handling mutates UI state, so marshal it instead of running it here.
            _ui.Post(_ => HandleDisconnected(ex.Message), null);
            return false;
        }
    }

    public bool SendBytes(byte[] bytes)
    {
        if (_disposed || InputLocked || !IsConnected || bytes.Length == 0) return false;
        try
        {
            _transport.Write(bytes);
            return true;
        }
        catch (Exception ex)
        {
            _ui.Post(_ => HandleDisconnected(ex.Message), null);
            return false;
        }
    }

    public void SendKey(Key key, ModifierKeys modifiers)
    {
        var bytes = TerminalKeyEncoder.Encode(key, modifiers, _buffer);
        if (bytes is not null) SendBytes(bytes);
    }

    public bool TryEncodeEscaped(string text, out byte[] bytes) =>
        TryEncodeEscaped(text, out bytes, out _);

    /// <summary>Encodes escaped input, keeping the parser's error for the caller.</summary>
    public bool TryEncodeEscaped(string text, out byte[] bytes, out string error) =>
        ByteSequenceParser.TryParse(text, ByteInputMode.Escape, _encoding, out bytes, out error);

    public bool IsScriptRunning => Volatile.Read(ref _scriptRunning) != 0;

    public async Task RunScriptAsync(IProgress<string>? progress, CancellationToken token)
    {
        if (_disposed || !IsConnected)
        {
            InjectSystem("脚本：会话未连接", true);
            return;
        }
        if (InputLocked)
        {
            InjectSystem("脚本：会话已锁定", true);
            return;
        }
        if (IsTransferActive)
        {
            InjectSystem("脚本：文件传输进行中，无法运行脚本", true);
            return;
        }
        if (Interlocked.Exchange(ref _scriptRunning, 1) != 0)
        {
            InjectSystem("脚本已在运行", true);
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _scriptCts = cts;
        lock (_echoLock) _expectCursor = _echoBaseChars;
        try
        {
            if (!AutomationScript.TryParse(_profile.Script, out var steps, out var error))
            {
                InjectSystem($"脚本解析失败：{error}", true);
                return;
            }
            if (steps.Count == 0)
            {
                InjectSystem("脚本为空", true);
                return;
            }

            InjectSystem($"脚本开始（{steps.Count} 步）");
            await AutomationScriptRunner.RunAsync(steps, this, progress, cts.Token)
                .ConfigureAwait(false);
            InjectSystem("脚本执行完成");
        }
        catch (OperationCanceledException)
        {
            InjectSystem("脚本已取消");
        }
        catch (Exception ex)
        {
            InjectSystem($"脚本失败：{ex.Message}", true);
        }
        finally
        {
            if (ReferenceEquals(_scriptCts, cts)) _scriptCts = null;
            cts.Dispose();
            Interlocked.Exchange(ref _scriptRunning, 0);
        }
    }

    public async Task<bool> WaitForOutputAsync(
        string pattern, bool isRegex, int timeoutMs, CancellationToken token)
    {
        if (string.IsNullOrEmpty(pattern)) return true;

        Regex? regex = null;
        if (isRegex)
        {
            if (!RegexFactory.TryCompile(pattern, out var compiled, out _)) return false;
            regex = compiled;
        }

        long deadline = Clock() + Math.Clamp(timeoutMs, 100, 600000);
        while (Clock() < deadline)
        {
            token.ThrowIfCancellationRequested();
            string buffer;
            long bufferStart;
            lock (_echoLock)
            {
                long start = Math.Max(_expectCursor, _echoBaseChars);
                int from = (int)Math.Min(start - _echoBaseChars, _echo.Length);
                bufferStart = _echoBaseChars + from;
                buffer = _echo.ToString(from, _echo.Length - from);
            }

            bool matched;
            long matchEnd = -1;
            try
            {
                if (regex is not null)
                {
                    var match = regex.Match(buffer);
                    matched = match.Success;
                    if (matched) matchEnd = bufferStart + match.Index + match.Length;
                }
                else
                {
                    int index = buffer.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
                    matched = index >= 0;
                    if (matched) matchEnd = bufferStart + index + pattern.Length;
                }
            }
            catch
            {
                matched = false;
            }

            if (matched)
            {
                // Consume through the match so the next expect step cannot be
                // satisfied by output that a previous step already matched.
                lock (_echoLock)
                {
                    if (matchEnd > _expectCursor) _expectCursor = matchEnd;
                }
                return true;
            }

            await PollDelay(25, token).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// Starts a new expect window at the current end of received output. The
    /// script runner calls this before each send so the following expect step
    /// cannot be satisfied by an old prompt from before the command.
    /// </summary>
    public void MarkExpectBoundary()
    {
        lock (_echoLock) _expectCursor = _echoBaseChars + _echo.Length;
    }

    public void UpdateAutomationRules()
    {
        Automation.Update(_profile.ExpectRules, _profile.HighlightRules);
        PostUpdated();
    }

    public void CancelScript()
    {
        try
        {
            _scriptCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    public async Task SendBreakAsync()
    {
        if (InputLocked) return;
        try
        {
            await _transport.SendBreakAsync(BreakDurationMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandleDisconnected(ex.Message);
        }
    }

    public void SetDtr(bool enabled) => _transport.SetDtr(enabled);
    public void SetRts(bool enabled) => _transport.SetRts(enabled);

    /// <summary>
    /// Copies the fields a live session can honour without reconnecting. Everything
    /// else (port, baud, encoding, init commands) takes effect on reconnect.
    /// </summary>
    public void ApplyLiveSettings(SessionProfile updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        _profile.Name = updated.Name;
        _profile.LogDirectory = updated.LogDirectory;
        _profile.RawLog = updated.RawLog;
        _profile.AutoLog = updated.AutoLog;
        _profile.AutoReconnect = updated.AutoReconnect;
        _profile.TransportKind = updated.TransportKind;
        _profile.PipeName = updated.PipeName;
        _profile.TerminalColumns = updated.TerminalColumns;
        _profile.Serial.BreakDurationMs = updated.Serial.BreakDurationMs;
        if (_transport is SerialConnection serial) serial.SetAutoReconnect(updated.AutoReconnect);
    }

    public Task<bool> PasteAsync(string text, int lineDelayMs) =>
        PasteAsync(text, lineDelayMs, 0, waitForEcho: false, echoTimeoutMs: 3000);

    public async Task<bool> PasteAsync(string text, int lineDelayMs, int charDelayMs, bool waitForEcho, int echoTimeoutMs)
    {
        CancelPaste();
        var cts = new CancellationTokenSource();
        _pasteCts = cts;
        var token = cts.Token;

        lineDelayMs = Math.Clamp(lineDelayMs, 0, 5000);
        charDelayMs = Math.Clamp(charDelayMs, 0, 1000);
        echoTimeoutMs = Math.Clamp(echoTimeoutMs, 200, 60000);

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) return true;

        bool completed = true;
        IsPasting = true;
        try
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (token.IsCancellationRequested || _disposed || !IsConnected)
                {
                    completed = false;
                    break;
                }

                if (waitForEcho) ClearEchoBuffer();
                if (!await SendPasteLineAsync(lines[i], charDelayMs, token).ConfigureAwait(true))
                {
                    completed = false;
                    break;
                }

                PasteProgress?.Invoke(i + 1, lines.Count);

                if (waitForEcho)
                {
                    await WaitForEchoAsync(lines[i], echoTimeoutMs, token).ConfigureAwait(true);
                }

                if (i < lines.Count - 1 && lineDelayMs > 0)
                {
                    await Task.Delay(lineDelayMs, token).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            completed = false;
        }
        finally
        {
            IsPasting = false;
            if (ReferenceEquals(_pasteCts, cts)) _pasteCts = null;
            cts.Dispose();
        }

        return completed;
    }

    private async Task<bool> SendPasteLineAsync(string line, int charDelayMs, CancellationToken token)
    {
        if (charDelayMs <= 0) return SendTextCore(line + "\r", logTransmit: true);

        var enumerator = StringInfo.GetTextElementEnumerator(line);
        int index = 0;
        while (enumerator.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || !IsConnected) return false;
            if (index > 0) await Task.Delay(charDelayMs, token).ConfigureAwait(true);
            if (!SendTextCore((string)enumerator.Current, logTransmit: false)) return false;
            index++;
        }

        if (index > 0) await Task.Delay(charDelayMs, token).ConfigureAwait(true);
        if (_disposed || !IsConnected) return false;
        if (!SendTextCore("\r", logTransmit: false)) return false;
        _log.WriteTx(line);
        return true;
    }

    private void ClearEchoBuffer()
    {
        lock (_echoLock)
        {
            _echo.Clear();
            _echoBaseChars = 0;
            _expectCursor = 0;
        }
    }

    private async Task<bool> WaitForEchoAsync(string line, int timeoutMs, CancellationToken token)
    {
        var match = StripLineBreaks(line);
        if (match.Length == 0) return true;

        long deadline = Clock() + timeoutMs;
        while (Clock() < deadline)
        {
            token.ThrowIfCancellationRequested();
            string buffer;
            lock (_echoLock) buffer = _echo.ToString();
            // Device echo wraps long lines, so ignore CR/LF inserted by the terminal.
            if (StripLineBreaks(buffer).Contains(match, StringComparison.Ordinal)) return true;
            await PollDelay(20, token).ConfigureAwait(true);
        }
        return false;
    }

    private static string StripLineBreaks(string text)
    {
        if (!text.Contains('\r') && !text.Contains('\n')) return text;
        return text.Replace("\r", "").Replace("\n", "");
    }

    public void CancelPaste()
    {
        try
        {
            _pasteCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    public void StartLog(string? directory = null, bool? timestamps = null)
    {
        if (_disposed || _log.IsActive) return;
        try
        {
            var root = directory ?? _profile.LogDirectory;
            if (string.IsNullOrWhiteSpace(root)) root = _settings.EffectiveLogRoot;
            var path = LogService.BuildFilePath(root, _profile.Name);
            _log.Start(path, timestamps ?? _settings.LogTimestamps, new UTF8Encoding(false), _profile.RawLog);
        }
        catch (Exception ex)
        {
            App.LogError("start log", ex);
        }
    }

    public void StopLog() => _log.Stop();

    public bool ToggleLog()
    {
        if (_log.IsActive) StopLog();
        else StartLog();
        return _log.IsActive;
    }

    public void InjectSystem(string message, bool error = false)
    {
        if (_disposed) return;
        string color = error ? "248;81;73" : "139;147;167";
        lock (_buffer.SyncRoot)
        {
            _parser.Parse($"\r\n\x1b[38;2;{color}m[Lumen] {message}\x1b[0m\r\n");
            // Local injection never needs to answer the device.
            _pendingResponses.Clear();
        }
        PostUpdated();
    }

    public void ParseLocal(string escapeSequence)
    {
        if (_disposed) return;
        lock (_buffer.SyncRoot)
        {
            _parser.Parse(escapeSequence);
            _pendingResponses.Clear();
        }
        PostUpdated();
    }

    public async Task RunFileTransferAsync(
        TransferOptions options,
        IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        if (_disposed || !IsConnected)
            throw new InvalidOperationException("会话未连接，无法传输文件。");
        if (IsScriptRunning)
            throw new InvalidOperationException("脚本正在运行，无法开始文件传输。");

        var channel = new TransportTransferChannel(_transport);
        if (Interlocked.CompareExchange(ref _transferChannel, channel, null) is not null)
        {
            channel.Dispose();
            throw new InvalidOperationException("已有文件传输正在进行。");
        }

        ResetDecoder();
        ClearEchoBuffer();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        _transferCts = linked;
        try
        {
            await FileTransferEngine.RunAsync(options, channel, progress, linked.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _transferChannel, null);
            if (ReferenceEquals(_transferCts, linked)) _transferCts = null;
            linked.Dispose();

            // Hand any trailing prompt bytes back to the VT parser, then reset
            // decoder state so a mid-character cancellation cannot corrupt output.
            var remaining = channel.TakeRemaining();
            channel.Dispose();
            ResetDecoder();
            if (remaining.Length > 0 && !_disposed) Feed(remaining);
        }
    }

    public void AbortFileTransfer()
    {
        try
        {
            _transferCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _transferChannel?.Abort();
    }

    public void Disconnect()
    {
        if (_disposed || !IsConnected) return;
        IsConnected = false;
        AbortFileTransfer();
        try
        {
            _scriptCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _log.Stop();
        try
        {
            _transport.Dispose();
        }
        catch
        {
            // ignore
        }
        InjectSystem("已断开连接", false);
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsConnected = false;
        CancelPaste();
        AbortFileTransfer();
        try
        {
            _scriptCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _transport.DataReceived -= OnDataReceived;
        _transport.Disconnected -= OnDisconnected;
        _transport.Reconnected -= OnReconnected;
        Automation.Dispose();
        _ = _log.StopAsync();
        try
        {
            _transport.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}
