using System.IO;
using System.IO.Pipes;
using Lumen.Models;
using Lumen.Serial;
using Xunit;

// These test methods drive synchronous engines (the transfer protocol loop, the
// session poll loop, named-pipe I/O), so blocking waits are intentional here.
// xUnit1031 is disabled per file instead of for the whole project.
#pragma warning disable xUnit1031


namespace Lumen.Tests;

/// <summary>Transport lifecycle, pipe naming and the real named-pipe round trip.</summary>
public sealed class SerialTransportTests
{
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
    public void Disposed_Transports_Reject_Use()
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

        Assert.True(pipeWriteThrew, "disposed pipe write throws");

        bool pipeOpenThrew = false;
        try
        {
            disposedPipe.OpenAsync().GetAwaiter().GetResult();
        }
        catch (ObjectDisposedException)
        {
            pipeOpenThrew = true;
        }

        Assert.True(pipeOpenThrew, "disposed pipe open throws");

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

        Assert.True(demoWriteThrew, "disposed demo transport rejects writes");

        bool demoOpenThrew = false;
        try
        {
            disposedDemo.OpenAsync().GetAwaiter().GetResult();
        }
        catch (ObjectDisposedException)
        {
            demoOpenThrew = true;
        }

        Assert.True(demoOpenThrew, "disposed demo transport rejects open");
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
        bool threw = false;
        try
        {
            closedSerial.Write(new byte[] { 0xA5 });
        }
        catch (SerialException)
        {
            threw = true;
        }

        Assert.True(threw, "serial write on closed port throws");
    }

    [Fact]
    public void NamedPipeTransport_Normalizes_Pipe_Names()
    {
        Assert.True(NamedPipeTransport.NormalizePipeName(@"\\.\pipe\com_1") == "com_1" &&
            NamedPipeTransport.NormalizePipeName("pipe:com_2") == "com_2", "named pipe normalize");
    }

    [Fact]
    public void NamedPipeTransport_Exchanges_Data()
    {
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
            Assert.True(pipeRx, "named pipe receive");

            var pipeRead = Task.Run(() =>
            {
                var buffer = new byte[2];
                int read = 0;
                while (read < 2)
                {
                    int n = pipeServer.Read(buffer, read, 2 - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                return buffer;
            });
            pipeTransport.Write(new byte[] { 0x5A, 0x6B });
            bool pipeTx = pipeRead.Wait(3000) &&
                          pipeRead.Result[0] == 0x5A && pipeRead.Result[1] == 0x6B;
            Assert.True(pipeTx, "named pipe send");
        }
        catch (Exception ex)
        {
            Assert.Fail($"named pipe transport: {ex.Message}");
        }
        finally
        {
            pipeTransport.Dispose();
            pipeServer.Dispose();
        }
    }
}

#pragma warning restore xUnit1031
