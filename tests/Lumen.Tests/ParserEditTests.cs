using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>
/// Parser coverage the review listed as missing: SGR attributes, cursor movement,
/// erasing/inserting and the scrolling region (Q-03).
/// </summary>
public sealed class ParserEditTests
{
    private static (ScreenBuffer Buffer, VtParser Parser) NewTerminal(int columns = 20, int rows = 5)
    {
        var buffer = new ScreenBuffer(columns, rows);
        return (buffer, new VtParser(buffer));
    }

    [Fact]
    public void Sgr_Attributes_Set_And_Clear()
    {
        var (buffer, parser) = NewTerminal();

        parser.Parse("\x1b[1;2;3;4;5;7;8;9m");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Bold), "bold");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Dim), "dim");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Italic), "italic");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Underline), "underline");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Blink), "blink");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Reverse), "reverse");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Hidden), "hidden");
        Assert.True(buffer.PenFlags.HasFlag(CellFlags.Strike), "strike");

        parser.Parse("\x1b[22;23;24;25;27;28;29m");
        Assert.Equal(CellFlags.None, buffer.PenFlags);

        parser.Parse("\x1b[0m");
        Assert.Equal(CellFlags.None, buffer.PenFlags);
    }

    [Fact]
    public void Sgr_Palette_Ranges_And_Reset()
    {
        var (buffer, parser) = NewTerminal();

        parser.Parse("\x1b[31m");
        Assert.Equal(buffer.Palette.Colors[1], buffer.PenFg);
        parser.Parse("\x1b[42m");
        Assert.Equal(buffer.Palette.Colors[2], buffer.PenBg);
        parser.Parse("\x1b[94m");
        Assert.Equal(buffer.Palette.Colors[12], buffer.PenFg);
        parser.Parse("\x1b[105m");
        Assert.Equal(buffer.Palette.Colors[13], buffer.PenBg);

        parser.Parse("\x1b[39;49m");
        Assert.Equal(0u, buffer.PenFg);
        Assert.Equal(0u, buffer.PenBg);
    }

    [Fact]
    public void Cursor_Movement_And_Addressing()
    {
        var (buffer, parser) = NewTerminal();

        parser.Parse("\x1b[3;5H");
        Assert.Equal(2, buffer.CursorRow);
        Assert.Equal(4, buffer.CursorCol);

        parser.Parse("\x1b[2A");
        Assert.Equal(0, buffer.CursorRow);
        parser.Parse("\x1b[4B");
        Assert.Equal(4, buffer.CursorRow);
        parser.Parse("\x1b[3D");
        Assert.Equal(1, buffer.CursorCol);
        parser.Parse("\x1b[7G");
        Assert.Equal(6, buffer.CursorCol);
        parser.Parse("\x1b[2d");
        Assert.Equal(1, buffer.CursorRow);

        // Movement clamps to the screen instead of wrapping around.
        parser.Parse("\x1b[99C");
        Assert.Equal(19, buffer.CursorCol);
        parser.Parse("\x1b[99A");
        Assert.Equal(0, buffer.CursorRow);
    }

    [Fact]
    public void Origin_Mode_Addressing_Is_Relative_To_The_Region()
    {
        var (buffer, parser) = NewTerminal();
        parser.Parse("\x1b[2;4r");  // rows 2..4 (1-based)
        parser.Parse("\x1b[?6h");   // origin mode on
        parser.Parse("\x1b[3;1H");  // third row of the region (rows are 1-based)
        Assert.Equal(3, buffer.CursorRow);

        parser.Parse("\x1b[99;1H");
        Assert.Equal(buffer.ScrollBottom, buffer.CursorRow);

        parser.Parse("\x1b[?6l");
        parser.Parse("\x1b[3;1H");
        Assert.Equal(2, buffer.CursorRow);
    }

    [Fact]
    public void Erase_In_Line_And_Display()
    {
        var (buffer, parser) = NewTerminal(10, 3);
        parser.Parse("abcdefghij\r\n");
        parser.Parse("klmnopqrst\r\n");
        parser.Parse("uvwxyz");

        parser.Parse("\x1b[1;4H\x1b[K");
        Assert.Equal("abc", buffer.GetScreenLine(0).GetText());

        parser.Parse("\x1b[1;2H\x1b[1K");
        Assert.Equal("  c", buffer.GetScreenLine(0).GetText());

        parser.Parse("\x1b[2J");
        for (int row = 0; row < buffer.Rows; row++)
        {
            Assert.Equal("", buffer.GetScreenLine(row).GetText());
        }
    }

    [Fact]
    public void Insert_And_Delete_Characters_Shift_Text()
    {
        var (buffer, parser) = NewTerminal(10, 2);
        parser.Parse("abcdef");
        parser.Parse("\x1b[1;2H\x1b[2@");
        Assert.Equal("a  bcdef", buffer.GetScreenLine(0).GetText());

        parser.Parse("\x1b[1;2H\x1b[2P");
        Assert.Equal("abcdef", buffer.GetScreenLine(0).GetText());
    }

    [Fact]
    public void Scroll_Region_Scrolls_Only_Its_Rows()
    {
        var (buffer, parser) = NewTerminal(10, 5);
        for (int i = 0; i < 5; i++)
        {
            parser.Parse($"line{i}\r\n");
        }

        int scrollbackBefore = buffer.ScrollbackCount;
        parser.Parse("\x1b[2;4r");  // rows 2..4
        parser.Parse("\x1b[4;1H\n"); // line feed on the bottom of the region

        Assert.Equal(scrollbackBefore, buffer.ScrollbackCount);
        // The region rows 2..4 shifted up by one; rows outside it are untouched.
        Assert.Equal("line1", buffer.GetScreenLine(0).GetText());
        Assert.Equal("line3", buffer.GetScreenLine(1).GetText());
        Assert.Equal("line4", buffer.GetScreenLine(2).GetText());
        Assert.Equal("", buffer.GetScreenLine(3).GetText());
    }

    [Fact]
    public void Repeat_Character_Uses_The_Last_Rune()
    {
        var (buffer, parser) = NewTerminal();
        parser.Parse("A\x1b[3b");
        Assert.Equal("AAAA", buffer.GetScreenLine(0).GetText());
    }
}
