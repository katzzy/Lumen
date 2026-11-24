using System.Text;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>Parsing of operator input into raw bytes for the "send bytes" tools.</summary>
public sealed class ByteInputTests
{
    [Fact]
    public void Hex_Mode_Parses_Spaced_And_Prefixed_Bytes()
    {
        Assert.True(ByteSequenceParser.TryParse(
            "1B 5B 32 4A", ByteInputMode.Hex, Encoding.UTF8, out var hexBytes, out _) &&
            hexBytes.SequenceEqual(new byte[] { 0x1B, 0x5B, 0x32, 0x4A }),
            $"hex bytes: {string.Join(",", hexBytes)}");
        Assert.True(ByteSequenceParser.TryParse(
            "0x1B5B", ByteInputMode.Hex, Encoding.UTF8, out var hexBytes2, out _) &&
            hexBytes2.SequenceEqual(new byte[] { 0x1B, 0x5B }),
            $"hex bytes continuous and prefixed: {string.Join(",", hexBytes2)}");
    }

    [Fact]
    public void Escape_Mode_Parses_Escapes_And_Carets()
    {
        Assert.True(ByteSequenceParser.TryParse(
            "\\x1b[2J\\r\\n", ByteInputMode.Escape, Encoding.UTF8, out var escBytes, out _) &&
            escBytes.SequenceEqual(new byte[] { 0x1B, 0x5B, 0x32, 0x4A, 0x0D, 0x0A }),
            $"escape bytes: {string.Join(",", escBytes)}");
        Assert.True(ByteSequenceParser.TryParse(
            "^C", ByteInputMode.Escape, Encoding.UTF8, out var ctrlBytes, out _) &&
            ctrlBytes.SequenceEqual(new byte[] { 0x03 }),
            $"control caret: {string.Join(",", ctrlBytes)}");
        Assert.True(ByteSequenceParser.TryParse(
            "\\u4E2D", ByteInputMode.Escape, Encoding.UTF8, out var uBytes, out _) &&
            uBytes.SequenceEqual(new byte[] { 0xE4, 0xB8, 0xAD }),
            $"unicode escape: {string.Join(",", uBytes)}");
        Assert.True(!ByteSequenceParser.TryParse("\\q", ByteInputMode.Escape, Encoding.UTF8, out _, out _),
            "bad escape rejected");
        Assert.True(ByteSequenceParser.TryParse(
            "\\^C x\\^y", ByteInputMode.Escape, Encoding.UTF8, out var caretBytes, out _) &&
            caretBytes.SequenceEqual(Encoding.ASCII.GetBytes("^C x^y")),
            $"escaped caret is literal: {string.Join(",", caretBytes)}");
    }

    [Fact]
    public void Text_Mode_Passes_Bytes_Through()
    {
        Assert.True(ByteSequenceParser.TryParse(
            "AB", ByteInputMode.Text, Encoding.ASCII, out var textBytes, out _) &&
            textBytes.SequenceEqual(new byte[] { 0x41, 0x42 }),
            $"text mode: {string.Join(",", textBytes)}");
    }
}
