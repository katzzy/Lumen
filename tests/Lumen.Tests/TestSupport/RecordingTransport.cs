using System.Text;
using Lumen.Terminal;

namespace Lumen.Tests;

/// <summary>Terminal transport test double: records writes and lets a test emit input.</summary>
internal sealed class RecordingTransport : ITerminalTransport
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
        foreach (byte value in data)
        {
            Sent.Add(value);
        }
    }

    public Task SendBreakAsync(int durationMs) => Task.CompletedTask;
    public void SetDtr(bool enabled) { }
    public void SetRts(bool enabled) { }

    public void Emit(string text) => DataReceived?.Invoke(Encoding.UTF8.GetBytes(text));

    /// <summary>Emits raw bytes so a test can split a multi-byte character across chunks.</summary>
    public void Emit(ReadOnlySpan<byte> bytes) => DataReceived?.Invoke(bytes.ToArray());

    public void Dispose()
    {
        IsOpen = false;
    }
}
