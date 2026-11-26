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

public sealed class Terminal
{
    private enum ParseState { Text, Escape, Csi, String, StringEscape, Charset }
    private readonly Cell[][] history;
    private static readonly string[] PrintableAscii = Enumerable.Range(32, 95).Select(c => ((char)c).ToString()).ToArray();
    private int historyStart, historyCount;
    private long dropped;
    private Cell[][] screen;
    private Cell[][]? normal;
    private int x, y, savedX, savedY, normalX, normalY, top, bottom;
    private bool wrapPending, autoWrap = true, insertMode, originMode, graphicSet;
    private CellStyle style = new(-1, -1);
    private CellStyle savedStyle = new(-1, -1);
    private ParseState state;
    private readonly StringBuilder sequence = new();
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
        history = new Cell[historyLimit][];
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
            style = savedStyle = new(-1, -1);
            savedX = savedY = top = 0;
            bottom = Rows - 1;
            autoWrap = CursorVisible = true;
            ApplicationCursor = BracketedPaste = originMode = insertMode = graphicSet = wrapPending = false;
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
                            Accept(pair);
                            highSurrogate = '\0';
                            continue;
                        }
                        highSurrogate = '\0';
                        Accept(Rune.ReplacementChar);
                    }
                    if (char.IsHighSurrogate(c)) highSurrogate = c;
                    else Accept(Rune.TryCreate(c, out var rune) ? rune : Rune.ReplacementChar);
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
                int normalRemoved = Math.Min(Math.Max(0, Rows - rows), Math.Max(0, normalY - rows + 1));
                for (int i = 0; i < normalRemoved; i++) Push(normal[i]);
                normal = ResizeScreen(normal, columns, rows, normalRemoved);
                normalY = Math.Clamp(normalY - normalRemoved, 0, rows - 1);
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

    private static Cell[][] ResizeScreen(Cell[][] old, int columns, int rows, int removed)
    {
        var result = NewScreen(columns, rows);
        for (int row = 0; row < Math.Min(rows, old.Length - removed); row++)
        {
            int count = Math.Min(columns, old[row + removed].Length);
            Array.Copy(old[row + removed], result[row], count);
            if (count < old[row + removed].Length && old[row + removed][count].Text == Cell.Continuation)
                result[row][count - 1] = Cell.Empty(new(-1, -1));
        }
        return result;
    }

    public Cell[] At(long row)
    {
        if (row < FirstRow || row >= EndRow) return [];
        if (row >= ScreenRow) return screen[(int)(row - ScreenRow)];
        return history[(historyStart + (int)(row - dropped)) % history.Length];
    }

    public (long First, Cell[][] Lines) Snapshot(long start, int count)
    {
        lock (Sync)
        {
            start = Math.Clamp(start, FirstRow, EndRow);
            var lines = new Cell[(int)Math.Min(EndRow - start, count)][];
            for (int i = 0; i < lines.Length; i++)
            {
                long row = start + i;
                var cells = At(row);
                lines[i] = row < ScreenRow ? cells : (Cell[])cells.Clone();
            }
            return (start, lines);
        }
    }

    public static string Text(Cell[] row, int start = 0, int end = int.MaxValue)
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
                output.Append(Text(At(row), row == first ? firstColumn : 0, row == last ? lastColumn + 1 : int.MaxValue));
            }
            return output.ToString();
        }
    }

    private static Cell[][] NewScreen(int columns, int rows) =>
        Enumerable.Range(0, rows).Select(_ => Blank(columns, new(-1, -1))).ToArray();

    private static Cell[] Blank(int columns, CellStyle attr)
    {
        var row = new Cell[columns];
        Array.Fill(row, Cell.Empty(attr));
        return row;
    }

    private void Push(Cell[] row)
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
            screen[bottom] = Blank(Columns, style);
        }
    }

    private void ScrollDown(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Array.Copy(screen, top, screen, top + 1, bottom - top);
            screen[top] = Blank(Columns, style);
        }
    }

    private void LineFeed()
    {
        wrapPending = false;
        if (y == bottom) ScrollUp(1);
        else y = Math.Min(y + 1, Rows - 1);
    }

    private void Accept(Rune rune)
    {
        int value = rune.Value;
        if (value is 0x18 or 0x1a || (value == 0x07 && state is ParseState.String or ParseState.StringEscape))
        {
            state = ParseState.Text;
            return;
        }
        if (state == ParseState.StringEscape)
        {
            state = value == '\\' ? ParseState.Text : ParseState.String;
            return;
        }
        if (state == ParseState.String)
        {
            if (value == 0x1b) state = ParseState.StringEscape;
            return;
        }
        if (value == 0x1b) { state = ParseState.Escape; return; }
        if (value < 32 || value == 0x7f)
        {
            switch (value)
            {
                case 8: x = Math.Max(0, x - 1); wrapPending = false; break;
                case 9: x = Math.Min(Columns - 1, (x / 8 + 1) * 8); wrapPending = false; break;
                case 10: case 11: case 12: LineFeed(); break;
                case 13: x = 0; wrapPending = false; break;
            }
            return;
        }
        switch (state)
        {
            case ParseState.Escape:
                state = ParseState.Text;
                switch (value)
                {
                    case '[': sequence.Clear(); state = ParseState.Csi; break;
                    case ']': case 'P': case '^': case '_': state = ParseState.String; break;
                    case '(': case ')': state = ParseState.Charset; break;
                    case 'D': LineFeed(); break;
                    case 'E': x = 0; LineFeed(); break;
                    case 'M': if (y == top) ScrollDown(1); else y = Math.Max(0, y - 1); break;
                    case '7': Save(); break;
                    case '8': Restore(); break;
                    case 'c': Reset(); break;
                }
                return;
            case ParseState.Charset:
                graphicSet = value == '0';
                state = ParseState.Text;
                return;
            case ParseState.Csi:
                if (value is >= 0x40 and <= 0x7e)
                {
                    state = ParseState.Text;
                    Execute((char)value);
                }
                else if (value is >= 0x20 and <= 0x3f && sequence.Length < 128)
                    sequence.Append((char)value);
                else state = ParseState.Text;
                return;
            default:
                Put(rune);
                return;
        }
    }

    private void Put(Rune rune)
    {
        if (graphicSet && rune.Value is >= 0x60 and <= 0x7e)
            rune = new Rune("◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"[rune.Value - 0x60]);
        int width = Width(rune);
        if (width == 0)
        {
            int previous = wrapPending ? x : x - 1;
            if (previous >= 0 && screen[y][previous].Text == Cell.Continuation) previous--;
            var row = screen[y];
            if (previous >= 0 && row[previous].Text is { Length: < 48 } previousText)
                row[previous] = row[previous] with { Text = previousText + rune };
            return;
        }
        if (width > Columns) width = 1;
        if (wrapPending || x + width > Columns)
        {
            if (autoWrap) { x = 0; LineFeed(); }
            else if (x + width > Columns) return;
        }
        var line = screen[y];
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
        var row = screen[y];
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

    private void Execute(char command)
    {
        string raw = sequence.ToString();
        bool dec = raw.StartsWith('?');
        if (dec) raw = raw[1..];
        if (raw.Any(c => !char.IsAsciiDigit(c) && c != ';' && c != ':')) return;
        int[] values = raw.Replace(':', ';').Split(';').Select(p => int.TryParse(p, out int n) ? Math.Min(n, 999999) : 0).ToArray();
        int N(int index, int fallback = 1) => index >= values.Length || values[index] == 0 ? fallback : values[index];
        int first = N(0);
        if (dec && command is not ('h' or 'l' or 'n')) return;
        if ("ABCDEFGHf`adeILMPSTXrstu".Contains(command)) wrapPending = false;
        int minY = originMode ? top : 0, maxY = originMode ? bottom : Rows - 1;
        switch (command)
        {
            case 'A': y = Math.Clamp(y - first, minY, maxY); break;
            case 'B': case 'e': y = Math.Clamp(y + first, minY, maxY); break;
            case 'C': case 'a': x = Math.Min(Columns - 1, x + first); break;
            case 'D': x = Math.Max(0, x - first); break;
            case 'E': y = Math.Clamp(y + first, minY, maxY); x = 0; break;
            case 'F': y = Math.Clamp(y - first, minY, maxY); x = 0; break;
            case 'G': case '`': x = Math.Min(first - 1, Columns - 1); break;
            case 'd': y = Math.Min(minY + first - 1, maxY); break;
            case 'H': case 'f': y = Math.Min(minY + first - 1, maxY); x = Math.Min(N(1) - 1, Columns - 1); break;
            case 'J':
                if (values[0] == 3 && normal is null)
                {
                    dropped += historyCount;
                    Array.Clear(history);
                    historyCount = historyStart = 0;
                }
                else if (values[0] == 2)
                    for (int i = 0; i < Rows; i++) screen[i] = Blank(Columns, style);
                else if (values[0] == 0)
                {
                    ClearRange(screen[y], x, Columns);
                    for (int i = y + 1; i < Rows; i++) screen[i] = Blank(Columns, style);
                }
                else if (values[0] == 1)
                {
                    for (int i = 0; i < y; i++) screen[i] = Blank(Columns, style);
                    ClearRange(screen[y], 0, x + 1);
                }
                break;
            case 'K': ClearRange(screen[y], values[0] == 0 ? x : 0, values[0] == 1 ? x + 1 : Columns); break;
            case '@': EditCharacters(first, 'I'); break;
            case 'P': EditCharacters(first, 'D'); break;
            case 'X': EditCharacters(first, 'X'); break;
            case 'S': ScrollUp(Math.Min(first, bottom - top + 1)); break;
            case 'T': ScrollDown(Math.Min(first, bottom - top + 1)); break;
            case 'L': case 'M':
                if (y >= top && y <= bottom)
                {
                    int previous = top;
                    top = y;
                    int count = Math.Min(first, bottom - top + 1);
                    if (command == 'L') ScrollDown(count);
                    else
                    {
                        Array.Copy(screen, y + count, screen, y, bottom - y + 1 - count);
                        for (int i = bottom - count + 1; i <= bottom; i++) screen[i] = Blank(Columns, style);
                    }
                    top = previous;
                }
                break;
            case 'r':
                int end = Math.Min(Rows, N(1, Rows)) - 1;
                if (first - 1 < end) { top = first - 1; bottom = end; x = 0; y = originMode ? top : 0; }
                break;
            case 'm': ApplyStyle(values); break;
            case 's': Save(); break;
            case 'u': Restore(); break;
            case 'h': case 'l': foreach (int mode in values) SetMode(mode, dec, command == 'h'); break;
            case 'n':
                if (first == 5 && !dec) Reply?.Invoke("\x1b[0n");
                if (first == 6) Reply?.Invoke($"\x1b[{(dec ? "?" : "")}{y - minY + 1};{x + 1}R");
                break;
            case 'c': if (!dec) Reply?.Invoke("\x1b[?1;2c"); break;
        }
    }

    private void ApplyStyle(int[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            int n = values[i];
            if (n is 38 or 48 && i + 2 < values.Length)
            {
                int color = -1;
                if (values[i + 1] == 5) { color = Math.Clamp(values[i + 2], 0, 255); i += 2; }
                else if (values[i + 1] == 2 && i + 4 < values.Length)
                {
                    color = 0x1000000 | Math.Clamp(values[i + 2], 0, 255) << 16 |
                        Math.Clamp(values[i + 3], 0, 255) << 8 | Math.Clamp(values[i + 4], 0, 255);
                    i += 4;
                }
                if (color >= 0) style = n == 38 ? style with { Foreground = color } : style with { Background = color };
                continue;
            }
            style = n switch
            {
                0 => new(-1, -1), 1 => style with { Bold = true }, 4 => style with { Underline = true },
                7 => style with { Inverse = true }, 22 => style with { Bold = false },
                24 => style with { Underline = false }, 27 => style with { Inverse = false },
                >= 30 and <= 37 => style with { Foreground = n - 30 }, 39 => style with { Foreground = -1 },
                >= 40 and <= 47 => style with { Background = n - 40 }, 49 => style with { Background = -1 },
                >= 90 and <= 97 => style with { Foreground = n - 82 },
                >= 100 and <= 107 => style with { Background = n - 92 }, _ => style
            };
        }
    }

    private void SetMode(int mode, bool dec, bool enabled)
    {
        if (!dec) { if (mode == 4) insertMode = enabled; return; }
        switch (mode)
        {
            case 1: ApplicationCursor = enabled; break;
            case 6: originMode = enabled; x = 0; y = enabled ? top : 0; wrapPending = false; break;
            case 7: autoWrap = enabled; wrapPending = false; break;
            case 25: CursorVisible = enabled; break;
            case 2004: BracketedPaste = enabled; break;
            case 47: case 1047: case 1049:
                if (enabled && normal is null)
                {
                    normal = screen;
                    normalX = x; normalY = y;
                    screen = NewScreen(Columns, Rows);
                    x = y = 0;
                }
                else if (!enabled && normal is not null)
                {
                    screen = normal;
                    normal = null;
                    x = Math.Min(normalX, Columns - 1); y = Math.Min(normalY, Rows - 1);
                }
                top = 0; bottom = Rows - 1; wrapPending = false;
                break;
        }
    }

    private void Save() { savedX = x; savedY = y; savedStyle = style; }
    private void Restore()
    {
        x = Math.Min(savedX, Columns - 1); y = Math.Min(savedY, Rows - 1);
        style = savedStyle; wrapPending = false;
    }
    private void Reset()
    {
        normal = null; x = y = top = 0; bottom = Rows - 1;
        style = new(-1, -1); screen = NewScreen(Columns, Rows);
        autoWrap = CursorVisible = true;
        ApplicationCursor = BracketedPaste = originMode = insertMode = graphicSet = wrapPending = false;
    }
}
