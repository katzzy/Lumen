namespace Lumen.Terminal;

public sealed class ReflowResult
{
    public List<TerminalLine> Lines { get; } = new();
    public int CursorLine { get; set; }
    public int CursorColumn { get; set; }
}

/// <summary>
/// Rewraps terminal lines after a column change. A group of lines joined by
/// <see cref="TerminalLine.Wrapped"/> is treated as one logical line, so resizing
/// the window no longer truncates or drops content.
/// </summary>
public static class TerminalReflow
{
    public static ReflowResult Reflow(
        IReadOnlyList<TerminalLine> source,
        int columns,
        int cursorLine,
        int cursorColumn)
    {
        columns = Math.Max(2, columns);
        var result = new ReflowResult();
        if (source.Count == 0)
        {
            result.Lines.Add(new TerminalLine(columns));
            return result;
        }

        int index = 0;
        var cells = new List<Cell>(1024);
        while (index < source.Count)
        {
            int start = index;
            while (index + 1 < source.Count && source[index].Wrapped) index++;
            int end = index;
            ReflowGroup(source, start, end, columns, cursorLine, cursorColumn, result, cells);
            index++;
        }

        if (result.Lines.Count == 0) result.Lines.Add(new TerminalLine(columns));
        result.CursorLine = Math.Clamp(result.CursorLine, 0, result.Lines.Count - 1);
        result.CursorColumn = Math.Clamp(result.CursorColumn, 0, columns - 1);
        return result;
    }

    private static void ReflowGroup(
        IReadOnlyList<TerminalLine> source,
        int start,
        int end,
        int columns,
        int cursorLine,
        int cursorColumn,
        ReflowResult result,
        List<Cell> cells)
    {
        int groupStart = result.Lines.Count;
        bool cursorInGroup = cursorLine >= start && cursorLine <= end;

        // Collect the logical line, dropping the blank cells that were only added
        // because a wide glyph did not fit at an old right edge: re-laying them out
        // would turn them into real spaces in the middle of CJK text.
        cells.Clear();
        int cursorOffset = 0;
        bool cursorSeen = false;
        for (int line = start; line <= end; line++)
        {
            var lineCells = source[line].Cells;
            int limit = line == cursorLine ? Math.Min(cursorColumn, lineCells.Length) : -1;
            for (int c = 0; c < lineCells.Length; c++)
            {
                if (c == limit)
                {
                    cursorOffset = cells.Count;
                    cursorSeen = true;
                }

                var cell = lineCells[c];
                if ((cell.Flags & CellFlags.ReflowPadding) != 0) continue;
                cells.Add(cell);
            }

            if (line == cursorLine && !cursorSeen)
            {
                cursorOffset = cells.Count;
                cursorSeen = true;
            }
        }

        int endCell = cells.Count;
        while (endCell > 0 && IsBlank(cells[endCell - 1])) endCell--;

        if (endCell == 0 && !cursorInGroup)
        {
            result.Lines.Add(new TerminalLine(columns));
            return;
        }

        // The cursor may sit past the trimmed content (a shell prompt ends with a
        // space); the layout has to cover it so the cursor is not pulled left.
        int layoutEnd = Math.Max(endCell, cursorInGroup ? cursorOffset : 0);
        if (layoutEnd == 0)
        {
            result.Lines.Add(new TerminalLine(columns));
            if (cursorInGroup)
            {
                result.CursorLine = groupStart;
                result.CursorColumn = 0;
            }
            return;
        }

        int position = 0;
        while (position < layoutEnd)
        {
            var line = new TerminalLine(columns);
            int column = 0;
            while (position < layoutEnd && column < columns)
            {
                var cell = cells[position];
                bool wide = (cell.Flags & CellFlags.Wide) != 0;

                if (wide)
                {
                    if (column + 2 > columns)
                    {
                        // A double-width glyph cannot straddle the right edge; pad
                        // this cell and retry the glyph at the start of the next line.
                        line.Cells[column] = new Cell
                        {
                            Rune = ' ',
                            Flags = CellFlags.ReflowPadding
                        };
                        column++;
                        break;
                    }

                    line.Cells[column] = cell;
                    if (position + 1 < cells.Count &&
                        (cells[position + 1].Flags & CellFlags.WideTail) != 0)
                    {
                        line.Cells[column + 1] = cells[position + 1];
                    }
                    position += 2;
                    column += 2;
                }
                else
                {
                    line.Cells[column] = cell;
                    position++;
                    column++;
                }
            }
            result.Lines.Add(line);
        }

        for (int line = groupStart; line < result.Lines.Count - 1; line++)
        {
            result.Lines[line].Wrapped = true;
        }

        if (cursorInGroup)
        {
            int offset = Math.Clamp(cursorOffset, 0, layoutEnd);
            // When the prompt ends exactly on a cell boundary, keep the cursor
            // on the last cell (pending-wrap semantics) instead of pushing it
            // onto an imaginary next line.
            if (offset == layoutEnd && layoutEnd > 0 && layoutEnd % columns == 0) offset = layoutEnd - 1;
            result.CursorLine = groupStart + offset / columns;
            result.CursorColumn = offset % columns;
        }
    }

    private static bool IsBlank(Cell cell) =>
        (cell.Flags & CellFlags.ReflowPadding) != 0 ||
        ((cell.Rune == ' ' || cell.Rune == 0) &&
         cell.Fg == 0 &&
         cell.Bg == 0 &&
         cell.Flags == CellFlags.None &&
         cell.Combining is null);
}
