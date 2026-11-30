using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Lumen.Core;
using Microsoft.Win32.SafeHandles;

namespace Lumen.Serial;

public sealed class WindowsSerial : IConnection
{
    private readonly FileStream stream;
    private readonly SafeFileHandle handle;
    private readonly object control = new();
    private SerialSettings settings;

    private WindowsSerial(SafeFileHandle handle, SerialSettings settings)
    {
        this.handle = handle;
        this.settings = settings;
        Apply(settings);
        stream = new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: true);
    }

    public static string[] Ports() => ReadPorts();

    private static string[] ReadPorts()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        if (key is null) return [];
        return key.GetValueNames().Select(name => key.GetValue(name)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(port => TryGetPortNumber(port, out int number) ? number : int.MaxValue)
            .ToArray();
    }

    public static bool TryGetPortNumber(string? port, out int number)
    {
        number = 0;
        return port is not null && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number > 0;
    }

    public static WindowsSerial Open(string port, SerialSettings settings)
    {
        if (!TryGetPortNumber(port, out int number))
            throw new ArgumentException("Select a valid COM port.");
        var handle = CreateFile($@"\\.\COM{number}", 0xC0000000, 0, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception();
            handle.Dispose();
            throw error;
        }
        try { return new WindowsSerial(handle, settings); }
        catch { handle.Dispose(); throw; }
    }

    public static async ValueTask<IConnection> OpenAsync(string port, SerialSettings settings, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var cancellation = deadline.Token;
        var pending = Task.Run(() =>
        {
            using var thread = OpenThread(0x0001, false, GetCurrentThreadId());
            using var registration = cancellation.UnsafeRegister(_ =>
            {
                if (!thread.IsInvalid) CancelSynchronousIo(thread);
            }, null);
            cancellation.ThrowIfCancellationRequested();
            var connection = Open(port, settings);
            if (!cancellation.IsCancellationRequested) return connection;
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new OperationCanceledException(cancellation);
        }, cancellation);
        try { return await pending.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // Some Bluetooth drivers complete CreateFile after cancellation. Close any handle
            // delivered in that race, without keeping the window or the old session alive.
            _ = ReleaseAbandonedOpenAsync(pending);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"Opening {port} exceeded 8 seconds.");
        }
    }

    private static async Task ReleaseAbandonedOpenAsync(Task<WindowsSerial> pending)
    {
        try { await (await pending.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* The original caller has already observed cancellation. */ }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.IsEmpty)
            return 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count != 0)
                return count;
            // Some USB drivers surface line faults separately from a completed read.
            Check(ClearCommError(handle, out _, IntPtr.Zero));
        }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token) =>
        stream.WriteAsync(data, token);

    public void ChangeBaud(int baud)
    {
        lock (control)
            Apply(settings with { Baud = baud });
    }

    public void SetLines(bool dtr, bool rts)
    {
        lock (control)
            Apply(settings with { Dtr = dtr, Rts = rts });
    }

    public bool GetDsr()
    {
        lock (control)
        {
            Check(GetCommModemStatus(handle, out uint flags));
            return (flags & 0x20) != 0;
        }
    }

    public async Task BreakAsync(TimeSpan duration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(SetCommBreak(handle));
        try { await Task.Delay(duration, token).ConfigureAwait(false); }
        finally { Check(ClearCommBreak(handle)); }
    }

    private void Apply(SerialSettings next)
    {
        next.Validate();
        var dcb = new Dcb { Length = (uint)Marshal.SizeOf<Dcb>() };
        Check(GetCommState(handle, ref dcb));
        dcb.Baud = (uint)next.Baud;
        dcb.ByteSize = (byte)next.DataBits;
        dcb.Parity = (byte)next.Parity;
        dcb.StopBits = (byte)next.StopBits;
        dcb.Flags = 1u | (next.Parity == Parity.None ? 0u : 2u)
            | (next.Flow == FlowControl.RtsCts ? 4u | (2u << 12) : next.Rts ? 1u << 12 : 0u)
            | (next.Flow == FlowControl.DtrDsr ? 8u | (2u << 4) : next.Dtr ? 1u << 4 : 0u)
            | (next.Flow == FlowControl.XonXoff ? (1u << 8) | (1u << 9) | (1u << 7) : 0u);
        dcb.XonChar = 0x11;
        dcb.XoffChar = 0x13;
        dcb.XonLimit = 128;
        dcb.XoffLimit = 128;
        Check(SetCommState(handle, ref dcb));
        // Return as soon as data arrives, or after a short idle read. A slow port still
        // needs enough time to clock out a complete transfer frame.
        uint writeMillisecondsPerByte = (uint)Math.Ceiling(12_000.0 / next.Baud);
        var timeouts = new Timeouts(uint.MaxValue, uint.MaxValue, 100, writeMillisecondsPerByte, 5000);
        Check(SetCommTimeouts(handle, ref timeouts));
        settings = next;
    }

    public ValueTask DisposeAsync()
    {
        lock (control)
            return stream.DisposeAsync();
    }

    private static void Check(bool success)
    {
        if (!success)
            throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint Length, Baud, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte ByteSize, Parity, StopBits, XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Timeouts(uint ReadInterval, uint ReadMultiplier, uint ReadConstant,
        uint WriteMultiplier, uint WriteConstant);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetCommState(SafeFileHandle handle, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommState(SafeFileHandle handle, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommTimeouts(SafeFileHandle handle, ref Timeouts timeouts);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ClearCommError(SafeFileHandle handle, out uint errors, IntPtr status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommBreak(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ClearCommBreak(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetCommModemStatus(SafeFileHandle handle, out uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle OpenThread(uint access, bool inherit, uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelSynchronousIo(SafeFileHandle thread);
}
