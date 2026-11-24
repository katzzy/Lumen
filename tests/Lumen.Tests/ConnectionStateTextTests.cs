using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// The connection indicator must not rely on colour alone (X-02): its text and the
/// hollow-ring rule are pinned here.
/// </summary>
public sealed class ConnectionStateTextTests
{
    [Theory]
    [InlineData(true, false, false, "已连接")]
    [InlineData(false, true, false, "连接中")]
    [InlineData(false, false, true, "自动重连中")]
    [InlineData(false, false, false, "未连接")]
    [InlineData(false, true, true, "连接中")]
    public void Describe_Reports_The_State(bool connected, bool connecting, bool reconnecting, string expected)
    {
        Assert.Equal(expected, ConnectionStateText.Describe(connected, connecting, reconnecting));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Connected_And_Connecting_Dots_Are_Filled(bool connected, bool connecting)
    {
        Assert.False(ConnectionStateText.IsHollow(connected, connecting));
    }

    [Fact]
    public void Disconnected_Dot_Is_A_Hollow_Ring()
    {
        Assert.True(ConnectionStateText.IsHollow(connected: false, connecting: false));
    }
}
