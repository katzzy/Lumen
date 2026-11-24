using System.Text;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>VT parser behaviour: modes, replies, control strings and key encoding.</summary>
public sealed class ParserTests
{
    [Fact]
    public void Mouse_Tracking_Modes_Set_And_Reset()
    {
        var mouseBuffer = new ScreenBuffer(80, 24);
        var mouseParser = new VtParser(mouseBuffer);
        mouseParser.Parse("\x1b[?1002h\x1b[?1006h");
        Assert.True(mouseBuffer.MouseTracking == MouseTrackingMode.Button &&
            mouseBuffer.MouseEncoding == MouseEncodingMode.Sgr,
            $"mouse button sgr mode: {mouseBuffer.MouseTracking}/{mouseBuffer.MouseEncoding}");
        mouseParser.Parse("\x1b[?1002l\x1b[?1006l");
        Assert.True(mouseBuffer.MouseTracking == MouseTrackingMode.None &&
            mouseBuffer.MouseEncoding == MouseEncodingMode.Default,
            $"mouse mode reset: {mouseBuffer.MouseTracking}/{mouseBuffer.MouseEncoding}");
        mouseParser.Parse("\x1b[?9h");
        Assert.True(mouseBuffer.MouseTracking == MouseTrackingMode.X10,
            $"mouse x10 mode: {mouseBuffer.MouseTracking}");
        mouseParser.Parse("\x1b[?3h");
        Assert.True(mouseBuffer.PreferredColumns == 132,
            $"deccolm 132: {mouseBuffer.PreferredColumns}");
        mouseParser.Parse("\x1b[?3l");
        Assert.True(mouseBuffer.PreferredColumns == 80,
            $"deccolm 80: {mouseBuffer.PreferredColumns}");
    }

    [Fact]
    public void DeviceAttribute_Replies_Are_Not_Answered_Again()
    {
        var daBuffer = new ScreenBuffer(80, 24);
        var daParser = new VtParser(daBuffer);
        var responses = new List<string>();
        daParser.Response = text => responses.Add(text);

        daParser.Parse("\x1b[?1;2c");
        Assert.True(responses.Count == 0, $"da reply is not answered: {string.Join("|", responses)}");

        daParser.Parse("\x1b[c");
        Assert.True(responses.Count == 1 && responses[0] == "\x1b[?1;2c",
            $"da1 query answered: {string.Join("|", responses)}");

        daParser.Parse("\x1b[>c");
        Assert.True(responses.Count == 2 && responses[1].StartsWith("\x1b[>0;", StringComparison.Ordinal),
            $"da2 query answered: {string.Join("|", responses)}");
    }

    [Fact]
    public void Unsupported_Private_And_Intermediate_Sequences_Are_Ignored()
    {
        var strictBuffer = new ScreenBuffer(80, 24);
        var strictParser = new VtParser(strictBuffer);
        strictParser.Parse("\x1b[>4;2m");
        Assert.True(strictBuffer.PenFlags == CellFlags.None,
            $"unknown private sgr ignored: {strictBuffer.PenFlags}");

        strictParser.Parse("AB\x1b[?u");
        Assert.True(strictBuffer.CursorCol == 2, $"kitty keyboard reply ignored: {strictBuffer.CursorCol}");

        strictParser.Parse("\x1b[1$r");
        Assert.True(strictBuffer.ScrollTop == 0 && strictBuffer.ScrollBottom == 23,
            $"decrqm ignored: {strictBuffer.ScrollTop}/{strictBuffer.ScrollBottom}");

        strictParser.Parse("\x1b[2 q");
        Assert.True(strictBuffer.CursorStyle == 2, $"decscusr applied: {strictBuffer.CursorStyle}");
    }

    [Fact]
    public void Multiple_Private_Modes_In_One_Sequence_All_Apply()
    {
        var multiBuffer = new ScreenBuffer(80, 24);
        var multiParser = new VtParser(multiBuffer);
        multiParser.Parse("\x1b[?1000;1006h");
        Assert.True(multiBuffer.MouseTracking == MouseTrackingMode.Normal &&
            multiBuffer.MouseEncoding == MouseEncodingMode.Sgr,
            $"multi mode set: {multiBuffer.MouseTracking}/{multiBuffer.MouseEncoding}");
        multiParser.Parse("\x1b[?25;7l");
        Assert.True(!multiBuffer.CursorVisible && !multiBuffer.AutoWrap,
            $"multi mode reset: {multiBuffer.CursorVisible}/{multiBuffer.AutoWrap}");
    }

    [Fact]
    public void Control_String_Ends_On_Cancel_Or_Escape()
    {
        var stringBuffer = new ScreenBuffer(80, 24);
        var stringParser = new VtParser(stringBuffer);
        var titles = new List<string>();
        stringParser.TitleChanged = title => titles.Add(title);

        stringParser.Parse("\x1b]0;secret\x18ok");
        Assert.True(titles.Count == 0, "osc aborted by can sets no title");
        Assert.True(stringBuffer.GetScreenLine(0).GetText().Contains("ok"),
            $"osc aborted by can resumes printing: {stringBuffer.GetScreenLine(0).GetText()}");

        stringParser.Parse("\x1b]0;title\x1b[1;1HX");
        Assert.True(titles.Count == 0, "osc terminated by esc sets no title");
        Assert.True(stringBuffer.GetScreenLine(0).GetText().StartsWith("X", StringComparison.Ordinal),
            $"osc terminated by esc sequence: {stringBuffer.GetScreenLine(0).GetText()}");

        stringParser.Parse("\x1b_apc payload\x1b\\Y");
        string apcText = stringBuffer.GetScreenLine(0).GetText();
        Assert.True(apcText.Contains('Y') && !apcText.Contains("apc"),
            $"apc payload not printed: {apcText}");
    }

    [Fact]
    public void Colon_SubParameters_Handle_Styles_And_Color_Space()
    {
        var colonBuffer = new ScreenBuffer(80, 24);
        var colonParser = new VtParser(colonBuffer);
        colonParser.Parse("\x1b[4:3m");
        Assert.True(colonBuffer.PenFlags.HasFlag(CellFlags.Underline) &&
            !colonBuffer.PenFlags.HasFlag(CellFlags.Italic),
            $"curly underline is only underline: {colonBuffer.PenFlags}");

        colonParser.Parse("\x1b[4:0m");
        Assert.True(!colonBuffer.PenFlags.HasFlag(CellFlags.Underline),
            $"underline style 0 clears: {colonBuffer.PenFlags}");

        colonParser.Parse("\x1b[38:2::255:0:0m");
        Assert.True(colonBuffer.PenFg == TerminalPalette.Pack(255, 0, 0),
            $"colon fg skips colourspace slot: {colonBuffer.PenFg}");

        colonParser.Parse("\x1b[38;5;196m");
        Assert.True(colonBuffer.PenFg == colonBuffer.Palette.Colors[196],
            $"semicolon indexed colour: {colonBuffer.PenFg}");
    }

    [Fact]
    public void Ris_Keeps_Scrollback()
    {
        var risBuffer = new ScreenBuffer(20, 3);
        for (int i = 0; i < 6; i++)
        {
            risBuffer.PrintString($"line{i}");
            risBuffer.CarriageReturn();
            risBuffer.LineFeed();
        }

        int beforeRis = risBuffer.ScrollbackCount;
        // ESC c (RIS), written as a concatenation on purpose: the literal "\x1bc"
        // is the single code point U+01BC because \x consumes up to four hex digits.
        new VtParser(risBuffer).Parse("\x1b" + "c");
        Assert.True(risBuffer.CursorRow == 0 && risBuffer.CursorCol == 0, "ris resets the cursor");
        Assert.True(beforeRis > 0 && risBuffer.ScrollbackCount == beforeRis,
            $"ris keeps scrollback: {beforeRis} -> {risBuffer.ScrollbackCount}");
    }

    [Fact]
    public void Line_Feed_New_Line_Mode_And_Soft_Reset()
    {
        var lnmBuffer = new ScreenBuffer(20, 3);
        var lnmParser = new VtParser(lnmBuffer);
        lnmParser.Parse("\x1b[20h");
        lnmBuffer.PrintString("abc");
        lnmParser.Parse("\n");
        Assert.True(lnmBuffer.CursorCol == 0, $"lnm makes lf return to column 0: {lnmBuffer.CursorCol}");
        lnmParser.Parse("\x1b[!p");
        Assert.True(!lnmBuffer.NewLineMode, "soft reset clears lnm");
    }

    [Fact]
    public void Zero_Width_Characters_And_C1_Controls_Do_Not_Occupy_A_Cell()
    {
        Assert.True(TerminalText.Width(0x200D) == 0, "zwj is zero width");
        Assert.True(TerminalText.Width(0x85) == 0, "c1 control is zero width");
        Assert.True(TerminalText.Width(0x231A) == 2, "watch emoji is wide");

        var zwjBuffer = new ScreenBuffer(10, 2);
        zwjBuffer.Print('a');
        zwjBuffer.Print(0x200D);
        zwjBuffer.Print(0x85);
        zwjBuffer.Print('b');
        Assert.True(zwjBuffer.CursorCol == 2 && zwjBuffer.GetScreenLine(0).Cells[1].Rune == 'b',
            $"zero width characters do not advance the cursor: col={zwjBuffer.CursorCol} " +
            $"cell={zwjBuffer.GetScreenLine(0).Cells[1].Rune}");
    }

    [Fact]
    public void Key_Encoding_Follows_Xterm_Modifiers()
    {
        var keyBuffer = new ScreenBuffer(80, 24);
        Assert.True(Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control, keyBuffer)!) == "\x1b[1;5D",
            "ctrl+left sends modifier: " + Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
                System.Windows.Input.Key.Left, System.Windows.Input.ModifierKeys.Control, keyBuffer)!));

        keyBuffer.AppCursorKeys = true;
        Assert.True(Encoding.ASCII.GetString(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Home, System.Windows.Input.ModifierKeys.None, keyBuffer)!) == "\x1bOH",
            "home honours app cursor keys");
        keyBuffer.AppCursorKeys = false;

        Assert.True(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.Back, System.Windows.Input.ModifierKeys.Alt, keyBuffer)!
            .SequenceEqual(new byte[] { 0x1B, 0x7F }),
            "alt+backspace sends esc del");

        Assert.True(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.OemQuestion, System.Windows.Input.ModifierKeys.Control, keyBuffer)!
            .SequenceEqual(new byte[] { 0x1F }),
            "ctrl+slash sends unit separator");

        Assert.True(TerminalKeyEncoder.Encode(
            System.Windows.Input.Key.A,
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt,
            keyBuffer)!.SequenceEqual(new byte[] { 0x1B, 0x01 }),
            "ctrl+alt keeps escape prefix");
    }
}
