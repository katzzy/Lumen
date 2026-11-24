using System.ComponentModel;
using System.Runtime.InteropServices;
using Lumen.Models;

namespace Lumen.Serial;

internal sealed class Win32SerialPort : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint PurgeTxClear = 0x0004;
    private const uint PurgeRxClear = 0x0008;
    private const uint SetBreakFunc = 8;
    private const uint ClearBreakFunc = 9;
    private const uint SetRtsFunc = 3;
    private const uint ClearRtsFunc = 4;
    private const uint SetDtrFunc = 5;
    private const uint ClearDtrFunc = 6;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    private const uint SetupQueueBytes = 65536;
    private const uint ReadTimeoutMs = 30;
    private const uint WriteTimeoutMs = 800;
    private const int IdlePollSleepMs = 4;
    private const int IdlePollsBeforeProbe = 50;
    private const int DisposeJoinTimeoutMs = 800;

    private IntPtr _handle = InvalidHandleValue;
    private Thread? _readThread;
    private volatile bool _running;
    private readonly object _writeLock = new();
    private readonly object _stateLock = new();
    private bool _dtr = true;
    private bool _rts = true;

    /// <summary>
    /// Set when Dispose gives up waiting for the read thread: the handle is then
    /// closed by the read thread itself so a recycled handle value is never used.
    /// </summary>
    private bool _closePending;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string>? Faulted;

    public bool IsOpen
    {
        get
        {
            lock (_stateLock)
            {
                return _handle != InvalidHandleValue && _handle != IntPtr.Zero;
            }
        }
    }

    public void Open(SerialConfig config)
    {
        var name = config.PortName.Trim();
        if (name.StartsWith(@"\\.\", StringComparison.Ordinal)) name = name[4..];
        if (!name.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            throw new SerialException($"无效的串口名称：{config.PortName}");
        }

        lock (_stateLock)
        {
            if (_handle != InvalidHandleValue && _handle != IntPtr.Zero)
            {
                throw new SerialException($"{name} 已经打开，请先关闭再重新打开。");
            }
        }

        // Reject a bad data-bit count instead of guessing: the clamped value used to
        // connect with eight-bit framing even when the profile asked for something
        // else (code review W-05). Normalize already repairs hand-edited files.
        if (!SerialConfig.IsValidDataBits(config.DataBits))
        {
            throw new SerialException(
                $"数据位需在 {SerialConfig.MinDataBits}-{SerialConfig.MaxDataBits} 之间（当前 {config.DataBits}）。");
        }

        var handle = CreateFile(
            @"\\.\" + name,
            GenericRead | GenericWrite,
            0,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle == InvalidHandleValue)
        {
            int err = Marshal.GetLastWin32Error();
            throw new SerialException(FriendlyError(name, err), new Win32Exception(err));
        }

        // The handle stays synchronous on purpose (code review W-03): Windows
        // serializes synchronous I/O on the file object, so a write can wait for
        // the read loop's short ReadFile timeout. Switching to
        // FILE_FLAG_OVERLAPPED needs an event-driven read/write path and a real
        // USB-UART device to measure against; the latency was not measured in this
        // codebase, so the simple path is kept.

        try
        {
            if (!SetupComm(handle, SetupQueueBytes, SetupQueueBytes))
            {
                App.LogError("serial setup", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            var dcb = new Dcb { DCBlength = (uint)Marshal.SizeOf<Dcb>() };
            if (!GetCommState(handle, ref dcb))
            {
                throw new SerialException($"无法读取 {name} 的串口参数。", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            dcb.BaudRate = (uint)config.BaudRate;
            dcb.ByteSize = (byte)config.DataBits;
            dcb.Parity = (byte)config.Parity;
            dcb.StopBits = (byte)config.StopBits;

            uint flags = 0x0001; // fBinary
            if (config.Parity != SerialParity.None) flags |= 0x0002; // fParity

            switch (config.FlowControl)
            {
                case SerialFlowControl.RtsCts:
                    flags |= 0x0004;          // fOutxCtsFlow
                    flags |= 2u << 12;        // RTS_CONTROL_HANDSHAKE
                    break;
                case SerialFlowControl.XonXoff:
                    flags |= 0x0100 | 0x0200; // fOutX | fInX
                    flags |= 1u << 12;        // RTS enable
                    break;
                default:
                    flags |= config.Rts ? 1u << 12 : 0u;
                    break;
            }

            flags |= config.Dtr ? 1u << 4 : 0u; // DTR_CONTROL_ENABLE
            dcb.Flags = flags;

            if (!SetCommState(handle, ref dcb))
            {
                throw new SerialException($"无法配置 {name}（{config.BaudRate} 波特率）。", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            var timeouts = new CommTimeouts
            {
                ReadIntervalTimeout = ReadTimeoutMs,
                ReadTotalTimeoutMultiplier = 0,
                ReadTotalTimeoutConstant = ReadTimeoutMs,
                WriteTotalTimeoutMultiplier = 0,
                WriteTotalTimeoutConstant = WriteTimeoutMs
            };
            if (!SetCommTimeouts(handle, ref timeouts))
            {
                throw new SerialException($"无法设置 {name} 的读写超时。", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            if (!PurgeComm(handle, PurgeRxClear | PurgeTxClear))
            {
                App.LogError("serial purge", new Win32Exception(Marshal.GetLastWin32Error()));
            }
            if (!EscapeCommFunction(handle, config.Dtr ? SetDtrFunc : ClearDtrFunc))
            {
                App.LogError("serial dtr", new Win32Exception(Marshal.GetLastWin32Error()));
            }
            if (config.FlowControl != SerialFlowControl.RtsCts)
            {
                if (!EscapeCommFunction(handle, config.Rts ? SetRtsFunc : ClearRtsFunc))
                {
                    App.LogError("serial rts", new Win32Exception(Marshal.GetLastWin32Error()));
                }
            }

            lock (_stateLock)
            {
                _handle = handle;
                _dtr = config.Dtr;
                _rts = config.Rts;
                _running = true;
            }

            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = $"Lumen serial {name}"
            };
            _readThread.Start();
        }
        catch
        {
            CloseHandle(handle);
            throw;
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[8192];
        int idlePolls = 0;
        try
        {
            while (_running)
            {
                IntPtr handle;
                lock (_stateLock) handle = _handle;
                if (handle == InvalidHandleValue || handle == IntPtr.Zero) break;

                bool ok;
                uint read;
                try
                {
                    ok = ReadFile(handle, buffer, (uint)buffer.Length, out read, IntPtr.Zero);
                }
                catch (Exception ex)
                {
                    if (_running) RaiseFaulted(ex.Message);
                    break;
                }

                if (!ok)
                {
                    if (!_running) break;
                    int err = Marshal.GetLastWin32Error();
                    RaiseFaulted(FriendlyError("串口", err));
                    break;
                }

                if (read == 0)
                {
                    // An unplugged USB adapter may keep ReadFile returning 0 instead
                    // of failing. Probe the handle so auto-reconnect can kick in.
                    if (++idlePolls >= IdlePollsBeforeProbe)
                    {
                        idlePolls = 0;
                        if (!ClearCommError(handle, out _, out _))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (_running) RaiseFaulted(FriendlyError("串口", err));
                            break;
                        }
                    }
                    Thread.Sleep(IdlePollSleepMs);
                    continue;
                }

                idlePolls = 0;
                try
                {
                    DataReceived?.Invoke(new ReadOnlyMemory<byte>(buffer, 0, (int)read));
                }
                catch
                {
                    // listener failures must not kill the read loop
                }
            }
        }
        finally
        {
            CloseHandleIfPending();
        }
    }

    /// <summary>
    /// Subscriber exceptions run on the bare read thread, so an unhandled one
    /// would take the whole process down. Log and continue instead.
    /// </summary>
    private void RaiseFaulted(string message)
    {
        try
        {
            Faulted?.Invoke(message);
        }
        catch (Exception ex)
        {
            App.LogError("serial faulted handler", ex);
        }
    }

    /// <summary>
    /// Called from the read thread when Dispose timed out waiting for it. The
    /// thread is the only remaining user of the handle, so it closes it.
    /// </summary>
    private void CloseHandleIfPending()
    {
        IntPtr handle;
        bool close;
        lock (_stateLock)
        {
            close = _closePending;
            _closePending = false;
            handle = _handle;
            if (close) _handle = InvalidHandleValue;
            _readThread = null;
        }

        if (close && handle != InvalidHandleValue && handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    public unsafe void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;

        lock (_writeLock)
        {
            IntPtr handle;
            lock (_stateLock) handle = _handle;
            if (handle == InvalidHandleValue || handle == IntPtr.Zero)
            {
                throw new SerialException("串口未打开。");
            }

            // Pin the caller's span: the previous version rented and copied into
            // an ArrayPool buffer and then allocated a new array on every partial
            // write.
            fixed (byte* start = data)
            {
                int length = data.Length;
                int offset = 0;
                while (offset < length)
                {
                    int remaining = length - offset;
                    if (!WriteFile(handle, start + offset, (uint)remaining, out uint written, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new SerialException(FriendlyError("串口写入", err), new Win32Exception(err));
                    }
                    if (written == 0)
                    {
                        throw new SerialException($"串口写入返回 0 字节（已写 {offset}/{length}）。");
                    }
                    offset += (int)written;
                }
            }
        }
    }

    public async Task SendBreakAsync(int durationMs)
    {
        IntPtr handle;
        lock (_stateLock) handle = _handle;
        if (handle == InvalidHandleValue || handle == IntPtr.Zero) return;

        EscapeCommFunction(handle, SetBreakFunc);
        try
        {
            await Task.Delay(Math.Clamp(
                durationMs,
                SerialConfig.MinBreakDurationMs,
                SerialConfig.MaxBreakDurationMs)).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock) handle = _handle;
            if (handle != InvalidHandleValue && handle != IntPtr.Zero)
            {
                EscapeCommFunction(handle, ClearBreakFunc);
            }
        }
    }

    public void SetDtr(bool enabled)
    {
        _dtr = enabled;
        IntPtr handle;
        lock (_stateLock) handle = _handle;
        if (handle == InvalidHandleValue || handle == IntPtr.Zero) return;
        EscapeCommFunction(handle, enabled ? SetDtrFunc : ClearDtrFunc);
    }

    public void SetRts(bool enabled)
    {
        _rts = enabled;
        IntPtr handle;
        lock (_stateLock) handle = _handle;
        if (handle == InvalidHandleValue || handle == IntPtr.Zero) return;
        EscapeCommFunction(handle, enabled ? SetRtsFunc : ClearRtsFunc);
    }

    public bool Dtr => _dtr;
    public bool Rts => _rts;

    public bool SetBaudRate(int baudRate)
    {
        if (baudRate < SerialConfig.MinBaudRate || baudRate > SerialConfig.MaxBaudRate) return false;
        lock (_writeLock)
        {
            IntPtr handle;
            lock (_stateLock) handle = _handle;
            if (handle == InvalidHandleValue || handle == IntPtr.Zero) return false;

            var dcb = new Dcb { DCBlength = (uint)Marshal.SizeOf<Dcb>() };
            if (!GetCommState(handle, ref dcb)) return false;
            dcb.BaudRate = (uint)baudRate;
            return SetCommState(handle, ref dcb);
        }
    }

    public bool TryGetPins(out SerialPins pins)
    {
        pins = default;
        IntPtr handle;
        lock (_stateLock) handle = _handle;
        if (handle == InvalidHandleValue || handle == IntPtr.Zero) return false;
        if (!GetCommModemStatus(handle, out uint status)) return false;

        pins = new SerialPins(
            Dsr: (status & 0x0020) != 0,
            Cts: (status & 0x0010) != 0,
            Ring: (status & 0x0040) != 0,
            Carrier: (status & 0x0080) != 0);
        return true;
    }

    public void Dispose()
    {
        Thread? thread;
        IntPtr handle;
        lock (_stateLock)
        {
            if (!_running && _handle == InvalidHandleValue) return;
            _running = false;
            handle = _handle;
            thread = _readThread;
        }

        if (handle != InvalidHandleValue && handle != IntPtr.Zero)
        {
            CancelIoEx(handle, IntPtr.Zero);
        }

        // A writer may be inside WriteFile with this very handle; the barrier keeps
        // it from touching a handle value that is about to be closed (and reused).
        lock (_writeLock)
        {
        }

        if (thread is not null && thread.IsAlive)
        {
            thread.Join(DisposeJoinTimeoutMs);
        }

        bool readThreadAlive = thread is not null && thread.IsAlive;
        lock (_stateLock)
        {
            if (readThreadAlive)
            {
                // Hand the close to the read thread; closing here could free the
                // handle while ReadFile still runs on it.
                _closePending = true;
                return;
            }

            _readThread = null;
            if (_handle != InvalidHandleValue && _handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
            }
            _handle = InvalidHandleValue;
        }
    }

    private static string FriendlyError(string port, int error)
    {
        return error switch
        {
            2 => $"{port} 不存在，请检查设备是否已连接。",
            5 => $"{port} 被其他程序占用，请关闭占用该串口的软件后重试。",
            31 => $"{port} 无法访问，设备可能已拔出。",
            1167 => $"{port} 未连接设备。",
            _ => $"无法打开 {port}（错误 {error}）。"
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public byte XonChar;
        public byte XoffChar;
        public byte ErrorChar;
        public byte EofChar;
        public byte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComStat
    {
        public uint Flags;
        public uint cbInQue;
        public uint cbOutQue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommState(IntPtr hFile, ref Dcb lpDcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommState(IntPtr hFile, ref Dcb lpDcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommTimeouts(IntPtr hFile, ref CommTimeouts lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupComm(IntPtr hFile, uint dwInQueue, uint dwOutQueue);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PurgeComm(IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool WriteFile(IntPtr hFile, byte* lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClearCommError(IntPtr hFile, out uint lpErrors, out ComStat lpStat);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommModemStatus(IntPtr hFile, out uint lpModemStat);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EscapeCommFunction(IntPtr hFile, uint dwFunc);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);
}

public readonly record struct SerialPins(bool Dsr, bool Cts, bool Ring, bool Carrier);

public sealed class SerialException : Exception
{
    public SerialException(string message) : base(message)
    {
    }

    public SerialException(string message, Exception inner) : base(message, inner)
    {
    }
}
