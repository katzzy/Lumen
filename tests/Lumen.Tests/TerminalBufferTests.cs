using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>Reflow and ScreenBuffer behaviour, migrated from the "Reflow" and
/// "Screen resizing" sections of the old console harness.</summary>
public sealed class TerminalBufferTests
{
    [Fact]
    public void Reflow_Rewraps_Wrapped_Lines()
    {
        var wrapped = new[]
        {
            TestData.Line("abcdefghij", 10, wrapped: true),
            TestData.Line("klmnopqrst", 10)
        };
        var reflow = TerminalReflow.Reflow(wrapped, 4, 1, 2);
        Assert.True(reflow.Lines.Count == 5, $"reflow line count: count={reflow.Lines.Count}");
        Assert.True(reflow.Lines[0].GetText() == "abcd", $"reflow first line: {reflow.Lines[0].GetText()}");
        Assert.True(reflow.Lines[0].Wrapped && !reflow.Lines[^1].Wrapped, "reflow wrapped flags");
        Assert.True(reflow.CursorLine == 3 && reflow.CursorColumn == 0,
            $"reflow cursor: cursor={reflow.CursorLine},{reflow.CursorColumn}");
    }

    [Fact]
    public void Reflow_Preserves_Wide_Glyph()
    {
        var wideLine = new TerminalLine(4);
        wideLine.Cells[0] = new Cell { Rune = 'a' };
        wideLine.Cells[1] = new Cell { Rune = 'a' };
        wideLine.Cells[2] = new Cell { Rune = 'a' };
        wideLine.Cells[3] = new Cell { Rune = '中', Flags = CellFlags.Wide };
        var wide = TerminalReflow.Reflow(new[] { wideLine }, 4, 0, 3);
        Assert.True(wide.Lines[0].GetText() == "aaa" && wide.Lines[1].GetText().StartsWith("中"),
            string.Join("|", wide.Lines.Select(l => l.GetText())));
    }

    [Fact]
    public void Reflow_Keeps_Prompt_Cursor_After_Hash()
    {
        var prompt = TerminalReflow.Reflow(new[] { TestData.Line("Switch#", 10) }, 5, 0, 7);
        Assert.True(prompt.CursorLine == 1 && prompt.CursorColumn == 2,
            $"prompt cursor after #: cursor={prompt.CursorLine},{prompt.CursorColumn}");
    }

    [Fact]
    public void Reflow_Keeps_Cursor_On_Boundary_Last_Cell()
    {
        var boundary = TerminalReflow.Reflow(new[] { TestData.Line("abcde", 5) }, 5, 0, 5);
        Assert.True(boundary.CursorLine == 0 && boundary.CursorColumn == 4,
            $"boundary cursor on last cell: cursor={boundary.CursorLine},{boundary.CursorColumn}");
    }

    [Fact]
    public void Resize_Width_Preserves_Text()
    {
        var buffer = new ScreenBuffer(10, 3);
        buffer.PrintString("abcdefghij");
        buffer.CarriageReturn();
        buffer.LineFeed();
        buffer.PrintString("klmno");
        buffer.Resize(5, 3);
        string text = string.Join("|", Enumerable.Range(0, buffer.TotalDisplayLines)
            .Select(i => buffer.GetDisplayLine(i)?.GetText() ?? ""));
        Assert.True(text.Contains("abcde") && text.Contains("fghij") && text.Contains("klmno"),
            $"width resize preserves text: {text}");
    }

    [Fact]
    public void Resize_Height_Preserves_Text()
    {
        var heightBuffer = new ScreenBuffer(20, 5);
        for (int i = 0; i < 4; i++)
        {
            heightBuffer.PrintString($"line{i}");
            heightBuffer.CarriageReturn();
            heightBuffer.LineFeed();
        }

        heightBuffer.Resize(20, 2);
        string heightText = string.Join("|", Enumerable.Range(0, heightBuffer.TotalDisplayLines)
            .Select(i => heightBuffer.GetDisplayLine(i)?.GetText() ?? ""));
        Assert.True(heightText.Contains("line0") && heightText.Contains("line3") && heightBuffer.Rows == 2,
            $"height resize preserves text: {heightText}");
    }

    [Fact]
    public void Scrollback_Is_Capped_By_Configured_Limit()
    {
        var ringBuffer = new ScreenBuffer(40, 3) { ScrollbackLimit = 10 };
        for (int i = 0; i < 25; i++)
        {
            ringBuffer.PrintString($"ring{i:D2}");
            ringBuffer.CarriageReturn();
            ringBuffer.LineFeed();
        }

        Assert.True(ringBuffer.ScrollbackCount == 10 && ringBuffer.ScrollbackLimit == 10,
            $"scrollback ring cap: count={ringBuffer.ScrollbackCount} cap={ringBuffer.ScrollbackLimit}");
    }

    [Fact]
    public void Resize_Marks_Full_Reflow_And_Rewraps()
    {
        var fullBuffer = new ScreenBuffer(100, 5);
        for (int i = 0; i < 700; i++)
        {
            fullBuffer.PrintString($"line {i:D4} " + new string('x', 30));
            fullBuffer.CarriageReturn();
            fullBuffer.LineFeed();
        }

        fullBuffer.Resize(60, 5);
        Assert.True(fullBuffer.NeedsFullReflow, "full reflow pending");
        fullBuffer.ReflowAll();
        Assert.True(!fullBuffer.NeedsFullReflow, "full reflow clears the pending flag");
        Assert.True(Enumerable.Range(0, fullBuffer.TotalDisplayLines)
                .All(i => fullBuffer.GetDisplayLine(i)?.Cells.Length == 60),
            "full reflow rewraps");
    }

    [Fact]
    public void TerminalLine_Text_And_Cell_Map_Handles_Wide_Glyphs()
    {
        var emojiLine = new TerminalLine(8);
        emojiLine.Cells[0] = new Cell { Rune = 'A' };
        emojiLine.Cells[1] = new Cell { Rune = 0x1F600, Flags = CellFlags.Wide };
        emojiLine.Cells[2] = new Cell { Flags = CellFlags.WideTail };
        emojiLine.Cells[3] = new Cell { Rune = 'B' };
        Assert.True(emojiLine.GetText() == "A😀B", $"emoji text: {emojiLine.GetText()}");
        var (emojiText, emojiMap) = emojiLine.GetTextWithCells();
        Assert.True(emojiText == "A😀B", $"emoji text with cells: {emojiText}");
        Assert.True(emojiMap.SequenceEqual(new[] { 0, 1, 1, 3 }),
            $"emoji text map: {string.Join(",", emojiMap)}");

        var cjkLine = new TerminalLine(4);
        cjkLine.Cells[0] = new Cell { Rune = '中', Flags = CellFlags.Wide };
        cjkLine.Cells[1] = new Cell { Flags = CellFlags.WideTail };
        cjkLine.Cells[2] = new Cell { Rune = 'A' };
        var (cjkText, cjkMap) = cjkLine.GetTextWithCells();
        Assert.True(cjkText == "中A", $"cjk text: {cjkText}");
        Assert.True(cjkMap.SequenceEqual(new[] { 0, 2 }),
            $"cjk text map: {string.Join(",", cjkMap)}");
    }

    [Fact]
    public void Combining_Mark_After_Last_Column_Stays_On_That_Cell()
    {
        var adjacentBuffer = new ScreenBuffer(4, 2);
        adjacentBuffer.Print('a');
        adjacentBuffer.Print('b');
        adjacentBuffer.Print('c');
        adjacentBuffer.Print('d'); // last column: pending wrap
        adjacentBuffer.Print(0x301);
        Assert.True(adjacentBuffer.GetScreenLine(0).Cells[3].Combining is not null,
            $"combining after last column: {adjacentBuffer.GetScreenLine(0).Cells[3].Combining ?? "null"}");
    }

    [Fact]
    public void Combining_Mark_After_Wide_Glyph_Stays_On_Lead_Cell()
    {
        var wideCombining = new ScreenBuffer(6, 2);
        wideCombining.Print(0x4E2D); // 中 occupies two cells
        wideCombining.Print(0x301);
        Assert.True(wideCombining.GetScreenLine(0).Cells[0].Combining is not null &&
            wideCombining.GetScreenLine(0).Cells[1].Combining is null,
            $"combining after wide glyph: {wideCombining.GetScreenLine(0).Cells[0].Combining ?? "null"}");
    }

    [Fact]
    public void Narrow_Overwrite_Clears_Wide_Tail()
    {
        var wideOverwrite = new ScreenBuffer(6, 2);
        wideOverwrite.Print(0x4E2D);
        wideOverwrite.SetCursor(0, 0);
        wideOverwrite.Print('x');
        Assert.True(wideOverwrite.GetScreenLine(0).Cells[0].Rune == 'x' &&
            (wideOverwrite.GetScreenLine(0).Cells[1].Flags & CellFlags.WideTail) == 0,
            $"narrow overwrite clears wide tail: rune={wideOverwrite.GetScreenLine(0).Cells[0].Rune} " +
            $"flags={wideOverwrite.GetScreenLine(0).Cells[1].Flags}");
    }

    [Fact]
    public void Delete_Keeps_Wide_Pairs_Consistent()
    {
        var wideDelete = new ScreenBuffer(6, 2);
        wideDelete.Print('a');
        wideDelete.Print(0x4E2D);
        wideDelete.Print('b');
        wideDelete.SetCursor(0, 1);
        wideDelete.DeleteChars(1);
        Assert.True((wideDelete.GetScreenLine(0).Cells[1].Flags & CellFlags.WideTail) == 0,
            $"delete keeps wide pairs consistent: {wideDelete.GetScreenLine(0).Cells[1].Flags}");
    }

    [Fact]
    public void ScrollUp_Is_Clamped_To_Scrolling_Region()
    {
        var scrollBuffer = new ScreenBuffer(10, 5);
        for (int i = 0; i < 5; i++)
        {
            scrollBuffer.PrintString("line\r\n");
        }

        int before = scrollBuffer.ScrollbackCount;
        scrollBuffer.ScrollUp(99999);
        Assert.True(scrollBuffer.ScrollbackCount - before <= 5,
            $"scroll up clamped: {before} -> {scrollBuffer.ScrollbackCount}");
    }

    [Fact]
    public void Full_Line_Erase_Clears_Wrapped_Flag()
    {
        var wrapBuffer = new ScreenBuffer(10, 3);
        wrapBuffer.PrintString("abcdefghij1234");
        wrapBuffer.SetCursor(0, 0);
        wrapBuffer.EraseInLine(2);
        Assert.True(!wrapBuffer.GetScreenLine(0).Wrapped, "full line erase clears wrapped");
    }

    [Fact]
    public void Reflow_Keeps_Cursor_After_Trailing_Space()
    {
        var promptSource = new List<TerminalLine> { TestData.Line("$ ", 10) };
        var promptReflow = TerminalReflow.Reflow(promptSource, 20, cursorLine: 0, cursorColumn: 2);
        Assert.True(promptReflow.CursorLine == 0 && promptReflow.CursorColumn == 2,
            $"reflow keeps cursor after trailing space: {promptReflow.CursorLine}/{promptReflow.CursorColumn}");
    }

    [Fact]
    public void Reflow_Drops_Wide_Padding()
    {
        var reflowSource = new List<TerminalLine>();
        var paddedLine = new TerminalLine(5);
        paddedLine.Cells[0] = new Cell { Rune = 0x4E2D, Flags = CellFlags.Wide };
        paddedLine.Cells[1] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
        paddedLine.Cells[2] = new Cell { Rune = 0x6587, Flags = CellFlags.Wide };
        paddedLine.Cells[3] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
        paddedLine.Cells[4] = new Cell { Rune = ' ', Flags = CellFlags.ReflowPadding };
        paddedLine.Wrapped = true;
        reflowSource.Add(paddedLine);
        var wideNext = new TerminalLine(5);
        wideNext.Cells[0] = new Cell { Rune = 0x5B57, Flags = CellFlags.Wide };
        wideNext.Cells[1] = new Cell { Rune = 0, Flags = CellFlags.WideTail };
        reflowSource.Add(wideNext);

        var wideReflow = TerminalReflow.Reflow(reflowSource, 8, cursorLine: 1, cursorColumn: 2);
        Assert.True(wideReflow.Lines[0].Cells[4].Rune == 0x5B57,
            $"reflow drops wide padding: {wideReflow.Lines[0].GetText()}");
    }

    [Fact]
    public void Scrollback_Respects_Memory_Budget()
    {
        var budgetBuffer = new ScreenBuffer(400, 5) { ScrollbackLimit = 100000 };
        int cap = budgetBuffer.ScrollbackLimit;
        int expected = ScreenBuffer.MaxScrollbackLinesFor(400);
        Assert.True(cap == expected, $"scrollback memory budget: cap={cap} expected={expected}");
        Assert.True(cap < 100000, $"scrollback memory budget caps the request: cap={cap}");

        var narrowBuffer = new ScreenBuffer(80, 5) { ScrollbackLimit = 100000 };
        Assert.True(narrowBuffer.ScrollbackLimit > cap,
            $"scrollback allows more lines when narrow: {narrowBuffer.ScrollbackLimit} vs {cap}");
    }

    [Fact]
    public void ReflowJob_Is_Invalidated_By_Version_Change()
    {
        var versionBuffer = new ScreenBuffer(40, 5);
        var versionParser = new VtParser(versionBuffer);
        long before = versionBuffer.Version;
        versionParser.Parse("hello");
        Assert.True(versionBuffer.Version > before, $"parse bumps the buffer version: {before} -> {versionBuffer.Version}");

        versionBuffer.Resize(20, 5);
        var reflowJob = new ScreenBuffer.ReflowJob(
            new List<TerminalLine>(), 0, 0, versionBuffer.Columns, versionBuffer.Rows,
            versionBuffer.Version);
        Assert.True(versionBuffer.IsReflowJobValid(reflowJob), "an unchanged buffer accepts the reflow job");
        versionParser.Parse("more");
        Assert.True(!versionBuffer.IsReflowJobValid(reflowJob), "a changed buffer invalidates the reflow job");
    }
}
