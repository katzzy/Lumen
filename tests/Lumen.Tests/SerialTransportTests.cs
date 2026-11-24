using System.IO;
using System.IO.Pipes;
using Lumen.Models;
using Lumen.Serial;
using Xunit;

namespace Lumen.Tests;

/// <summary>Transport lifecycle, pipe naming and the real named-pipe round trip.</summary>
public sealed class SerialTransportTests
{
    /// <summary>
    /// Generous fallback for a real pipe exchange: the assertions are driven by the
    /// receive/write completions, the timeout only stops a hung test.
    /// </summary>
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void NamedPipeTransport_NormalizePipeName_Strips_Known_Prefixes()
    {
        Assert.True(NamedPipeTransport.NormalizePipeName(@"\\.\pipe\com_1") == "com_1",
            "pipe normalize backslash prefix");
        Assert.True(NamedPipeTransport.NormalizePipeName(@"\\?\pipe\com_3") == "com_3",
            $"pipe normalize extended prefix: {NamedPipeTransport.NormalizePipeName(@"\\?\pipe\com_3")}");
        Assert.True(NamedPipeTransport.NormalizePipeName("pipe:com_2") == "com_2",
            "pipe normalize scheme prefix");
    }

    [Fact]
    public async Task Disposed_Transports_Reject_Use()
    {
        var disposedPipe = new NamedPipeTransport("lumen-test-disposed");
        disposedPipe.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposedPipe.Write(new byte[] { 1 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedPipe.OpenAsync());

        var disposedDemo = new DemoTransport();
        disposedDemo.Dispose();
        Assert.Throws<SerialException>(() => disposedDemo.Write(new byte[] { 0x41 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedDemo.OpenAsync());
    }

    [Fact]
    public void SerialPortEnumerator_GetPorts_Does_Not_Throw()
    {
        Assert.True(SerialPortEnumerator.GetPorts() is not null, "port enumeration does not throw");
    }

    [Fact]
    public void SerialConnection_Write_On_Closed_Port_Throws()
    {
        using var closedSerial = new SerialConnection(new SerialConfig { PortName = "COM77" });
        Assert.Throws<SerialException>(() => closedSerial.Write(new byte[] { 0xA5 }));
    }

    [Fact]
    public void NamedPipeTransport_Normalizes_Pipe_Names()
    {
        Assert.True(NamedPipeTransport.NormalizePipeName(@"\\.\pipe\com_1") == "com_1" &&
            NamedPipeTransport.NormalizePipeName("pipe:com_2") == "com_2", "named pipe normalize");
    }

    [Fact]
    public async Task NamedPipeTransport_Exchanges_Data()
    {
        string pipeName = "lumen-test-" + Guid.NewGuid().ToString("N");
        using var pipeServer = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var pipeTransport = new NamedPipeTransport(pipeName);

        // The receive side is signalled by the transport event, not by a poll.
        var pipeReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeTransport.DataReceived += data => pipeReceived.TrySetResult(data.ToArray());

        var acceptTask = pipeServer.WaitForConnectionAsync();
        await pipeTransport.OpenAsync().WaitAsync(PipeTimeout);
        await acceptTask.WaitAsync(PipeTimeout);

        await pipeServer.WriteAsync(new byte[] { 0xA5 });
        await pipeServer.FlushAsync();
        byte[] received = await pipeReceived.Task.WaitAsync(PipeTimeout);
        Assert.Equal(new byte[] { 0xA5 }, received);

        // Start reading before writing so the two directions cannot deadlock.
        byte[] sendBuffer = new byte[2];
        var readTask = ReadExactlyAsync(pipeServer, sendBuffer);
        pipeTransport.Write(new byte[] { 0x5A, 0x6B });
        await readTask.WaitAsync(PipeTimeout);
        Assert.Equal(new byte[] { 0x5A, 0x6B }, sendBuffer);
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read));
            Assert.True(n > 0, "pipe server read returned 0 before the payload was complete");
            read += n;
        }
    }
}
