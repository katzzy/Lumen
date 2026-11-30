using System.Globalization;
using System.Text;

namespace Lumen.Core;

public readonly record struct CellStyle(int Foreground = -1, int Background = -1, bool Bold = false,
    bool Underline = false, bool Inverse = false);
public readonly record struct Cell(string? Text, CellStyle Style)
{
    public const string Continuation = "";
    public static Cell Empty(CellStyle style) => new(null, style);
}

public sealed partial class Terminal
{
    private sealed class Row(int columns, CellStyle style)
    {
        public Cell[] Cells { get; private set; } = Blank(columns, style);
        private bool published;

        public Cell[] Edit()
        {
            // Once a frame holds an array, edits must use a new backing array.
            if (published)
            {
                Cells = (Cell[])Cells.Clone();
                published = false;
            }
            return Cells;
        }

        public ReadOnlyMemory<Cell> Capture()
        {
            published = true;
            return Cells;
        }
    }

    private readonly Row[] history;
    private static readonly string[] PrintableAscii = Enumerable.Range(32, 95).Select(c => ((char)c).ToString()).ToArray();
    private int historyStart, historyCount;
    private long dropped;
    private Row[] screen;
    private Row[]? normal;
    private int x, y, top, bottom;
    private bool wrapPending, autoWrap = true, insertMode, originMode;
    private bool graphicsG0, graphicsG1, useG1, designateG1;
    private CellStyle style = new(-1, -1);
    private readonly record struct CursorState(int X, int Y, CellStyle Style, bool G0, bool G1, bool UseG1, bool WrapPending);
    private CursorState savedCursor = new(0, 0, new(-1, -1), false, false, false, false);
    private CursorState normalCursor;
    private bool restoreNormalAttributes;
    private Decoder decoder;
    private char highSurrogate;
    public object Sync { get; } = new();
    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public bool ApplicationCursor { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public int CursorX => x;
    public long FirstRow => normal is null ? dropped : 0;
    public long ScreenRow => FirstRow + (normal is null ? historyCount : 0);
    public int CursorY => y;
    public long EndRow => ScreenRow + Rows;
    public event Action<string>? Reply;

    public Terminal(int columns, int rows, int historyLimit, string encoding)
    {
        Columns = columns;
        Rows = rows;
        bottom = rows - 1;
        history = new Row[historyLimit];
        screen = NewScreen(columns, rows);
        decoder = TerminalEncoding.Get(encoding).GetDecoder();
    }

    public void SetEncoding(string encoding)
    {
        lock (Sync)
        {
            decoder = TerminalEncoding.Get(encoding).GetDecoder();
            highSurrogate = '\0';
            state = ParseState.Text;
            if (normal is not null) SetMode(1049, dec: true, enabled: false);
            style = new(-1, -1);
            savedCursor = new(0, 0, style, false, false, false, false);
            top = 0;
            bottom = Rows - 1;
            autoWrap = CursorVisible = true;
            ApplicationCursor = BracketedPaste = originMode = insertMode = wrapPending = false;
            graphicsG0 = graphicsG1 = useG1 = designateG1 = false;
        }
    }

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        lock (Sync)
        {
            Span<char> chars = stackalloc char[4096];
            while (!bytes.IsEmpty)
            {
                decoder.Convert(bytes, chars, false, out int read, out int written, out _);
                bytes = bytes[read..];
                foreach (char c in chars[..written])
                {
                    if (highSurrogate != '\0')
                    {
                        if (Rune.TryCreate(highSurrogate, c, out var pair))
                        {
                            ConsumeRune(pair);
                            highSurrogate = '\0';
                            continue;
                        }
                        highSurrogate = '\0';
                        ConsumeRune(Rune.ReplacementChar);
                    }
                    if (char.IsHighSurrogate(c)) highSurrogate = c;
                    else ConsumeRune(Rune.TryCreate(c, out var rune) ? rune : Rune.ReplacementChar);
                }
            }
        }
    }

    public void Resize(int columns, int rows)
    {
        lock (Sync)
        {
            if (columns == Columns && rows == Rows) return;
            int removed = Math.Min(Math.Max(0, Rows - rows), Math.Max(0, y - rows + 1));
            if (normal is null)
                for (int i = 0; i < removed; i++) Push(screen[i]);
            screen = ResizeScreen(screen, columns, rows, removed);
            if (normal is not null)
            {
                int normalRemoved = Math.Min(Math.Max(0, Rows - rows), Math.Max(0, normalCursor.Y - rows + 1));
                for (int i = 0; i < normalRemoved; i++) Push(normal[i]);
                normal = ResizeScreen(normal, columns, rows, normalRemoved);
                normalCursor = normalCursor with { Y = Math.Clamp(normalCursor.Y - normalRemoved, 0, rows - 1), WrapPending = false };
            }
            Columns = columns;
            Rows = rows;
            y = Math.Clamp(y - removed, 0, rows - 1);
            x = Math.Min(x, columns - 1);
            top = 0;
            bottom = rows - 1;
            wrapPending = false;
        }
    }

    private static Row[] ResizeScreen(Row[] old, int columns, int rows, int removed)
    {
        var result = NewScreen(columns, rows);
        for (int row = 0; row < Math.Min(rows, old.Length - removed); row++)
        {
            var cells = old[row + removed].Cells;
            int count = Math.Min(columns, cells.Length);
            Array.Copy(cells, result[row].Cells, count);
            if (count < cells.Length && cells[count].Text == Cell.Continuation)
                result[row].Cells[count - 1] = Cell.Empty(new(-1, -1));
        }
        return result;
    }

    public Cell[] At(long row)
    {
        lock (Sync)
            return row < FirstRow || row >= EndRow ? [] : (Cell[])GetRow(row).Cells.Clone();
    }

    private Row GetRow(long row) => row >= ScreenRow ? screen[(int)(row - ScreenRow)]
        : history[(historyStart + (int)(row - dropped)) % history.Length];

    public (long First, int Count) ReadRows(long start, Span<ReadOnlyMemory<Cell>> rows)
    {
        lock (Sync)
        {
            start = Math.Clamp(start, FirstRow, EndRow);
            int count = (int)Math.Min(EndRow - start, rows.Length);
            for (int i = 0; i < count; i++) rows[i] = GetRow(start + i).Capture();
            return (start, count);
        }
    }

    public (long First, Cell[][] Lines) Snapshot(long start, int count)
    {
        lock (Sync)
        {
            start = Math.Clamp(start, FirstRow, EndRow);
            var lines = new Cell[(int)Math.Min(EndRow - start, count)][];
            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = (Cell[])GetRow(start + i).Cells.Clone();
            }
            return (start, lines);
        }
    }

    public static string Text(ReadOnlySpan<Cell> row, int start = 0, int end = int.MaxValue)
    {
        var output = new StringBuilder();
        for (int i = Math.Max(0, start); i < Math.Min(end, row.Length); i++)
            output.Append(row[i].Text ?? " ");
        return output.ToString().TrimEnd(' ');
    }

    public string Copy(long first, int firstColumn, long last, int lastColumn)
    {
        lock (Sync)
        {
            var output = new StringBuilder();
            for (long row = Math.Max(first, FirstRow); row <= Math.Min(last, EndRow - 1); row++)
            {
                if (output.Length != 0 || row > Math.Max(first, FirstRow)) output.AppendLine();
                output.Append(Text(GetRow(row).Cells, row == first ? firstColumn : 0, row == last ? lastColumn + 1 : int.MaxValue));
            }
            return output.ToString();
        }
    }

    private static Row[] NewScreen(int columns, int rows) =>
        Enumerable.Range(0, rows).Select(_ => new Row(columns, new(-1, -1))).ToArray();

    private static Cell[] Blank(int columns, CellStyle attr)
    {
        var row = new Cell[columns];
        Array.Fill(row, Cell.Empty(attr));
        return row;
    }

    private void Push(Row row)
    {
        if (historyCount == history.Length)
        {
            dropped++;
            if (history.Length == 0) return;
            history[historyStart] = row;
            historyStart = (historyStart + 1) % history.Length;
        }
        else
        {
            history[(historyStart + historyCount) % history.Length] = row;
            historyCount++;
        }
    }

    private void ScrollUp(int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (top == 0 && bottom == Rows - 1 && normal is null) Push(screen[top]);
            Array.Copy(screen, top + 1, screen, top, bottom - top);
            screen[bottom] = new Row(Columns, style);
        }
    }

    private void ScrollDown(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Array.Copy(screen, top, screen, top + 1, bottom - top);
            screen[top] = new Row(Columns, style);
        }
    }

    private void LineFeed()
    {
        wrapPending = false;
        if (y == bottom) ScrollUp(1);
        else y = Math.Min(y + 1, Rows - 1);
    }

    private void Put(Rune rune)
    {
        if ((useG1 ? graphicsG1 : graphicsG0) && rune.Value is >= 0x60 and <= 0x7e)
            rune = new Rune("◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"[rune.Value - 0x60]);
        int width = Width(rune);
        if (width == 0)
        {
            int previous = wrapPending ? x : x - 1;
            var currentRow = screen[y];
            var row = currentRow.Cells;
            if (previous >= 0 && row[previous].Text == Cell.Continuation) previous--;
            if (previous >= 0 && row[previous].Text is { Length: < 48 } previousText)
                currentRow.Edit()[previous] = row[previous] with { Text = previousText + rune };
            return;
        }
        if (width > Columns) width = 1;
        if (wrapPending || x + width > Columns)
        {
            if (autoWrap) { x = 0; LineFeed(); }
            else if (x + width > Columns) return;
        }
        var line = screen[y].Edit();
        if (insertMode) EditCharacters(width, 'I');
        ClearRange(line, x, x + width);
        line[x] = new(rune.Value is >= 32 and <= 126 ? PrintableAscii[rune.Value - 32] : rune.ToString(), style);
        if (width == 2) line[x + 1] = new(Cell.Continuation, style);
        wrapPending = autoWrap && x + width == Columns;
        x = Math.Min(Columns - 1, x + width);
    }

    private static int Width(Rune value)
    {
        if (Rune.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format) return 0;
        int v = value.Value;
        return v is >= 0x1100 and <= 0x115f or 0x2329 or 0x232a or >= 0x2e80 and <= 0xa4cf
            or >= 0xac00 and <= 0xd7a3 or >= 0xf900 and <= 0xfaff or >= 0xfe10 and <= 0xfe19
            or >= 0xfe30 and <= 0xfe6f or >= 0xff01 and <= 0xff60 or >= 0xffe0 and <= 0xffe6
            or >= 0x1f300 and <= 0x1faff or >= 0x20000 and <= 0x3fffd ? 2 : 1;
    }

    private void ClearRange(Cell[] row, int start, int end)
    {
        if (start >= end) return;
        if (row[start].Text == Cell.Continuation && start > 0) start--;
        if (end < Columns && row[end].Text == Cell.Continuation) end++;
        Array.Fill(row, Cell.Empty(style), start, end - start);
    }

    private void EditCharacters(int count, char command)
    {
        var row = screen[y].Edit();
        count = Math.Min(count, Columns - x);
        if (command == 'I')
        {
            if (row[x].Text == Cell.Continuation) row[x - 1] = Cell.Empty(style);
            int cut = Columns - count;
            if (cut > x && row[cut].Text == Cell.Continuation) row[cut - 1] = Cell.Empty(style);
            Array.Copy(row, x, row, x + count, Columns - x - count);
            Array.Fill(row, Cell.Empty(style), x, count);
        }
        else if (command == 'D')
        {
            ClearRange(row, x, x + count);
            Array.Copy(row, x + count, row, x, Columns - x - count);
            Array.Fill(row, Cell.Empty(style), Columns - count, count);
        }
        else ClearRange(row, x, x + count);
    }
}
