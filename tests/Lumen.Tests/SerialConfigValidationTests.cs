using Lumen.Models;
using Lumen.Serial;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// Data bits are validated instead of clamped (W-05): the transport refuses a value
/// it cannot put in the DCB, and the profile normalizer still repairs stored files.
/// </summary>
public sealed class SerialConfigValidationTests
{
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(9, false)]
    public void IsValidDataBits_Only_Accepts_5_To_8(int bits, bool expected)
    {
        Assert.Equal(expected, SerialConfig.IsValidDataBits(bits));
    }

    [Fact]
    public void Opening_With_Invalid_DataBits_Fails_Before_Touching_The_Port()
    {
        // COM77 does not exist, but the validation must throw first and mention
        // the range rather than a Win32 error (the message is what the user sees).
        var config = new SerialConfig { PortName = "COM77", DataBits = 9 };
        using var port = new Win32SerialPort();
        var error = Assert.Throws<SerialException>(() => port.Open(config));
        Assert.Contains("数据位", error.Message);
        Assert.Contains("5-8", error.Message);
    }

    [Fact]
    public void Normalize_Clamps_A_Stored_Profile()
    {
        var profile = SessionProfile.CreateDefault();
        profile.Serial.DataBits = 9;
        profile.Normalize();
        Assert.Equal(8, profile.Serial.DataBits);
    }
}
