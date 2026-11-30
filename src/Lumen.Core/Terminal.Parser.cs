using System.Text;

namespace Lumen.Core;

public sealed partial class Terminal
{
    private enum ParseState { Text, Escape, Csi, String, StringEscape, Charset }
    private ParseState state;
    private readonly StringBuilder sequence = new();

    private void ConsumeRune(Rune rune)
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
                case 14: useG1 = true; break;
                case 15: useG1 = false; break;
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
                    case '(': case ')': designateG1 = value == ')'; state = ParseState.Charset; break;
                    case 'D': LineFeed(); break;
                    case 'E': x = 0; LineFeed(); break;
                    case 'M': if (y == top) ScrollDown(1); else y = Math.Max(0, y - 1); break;
                    case '7': SaveCursor(); break;
                    case '8': RestoreSavedCursor(); break;
                    case 'c': ResetTerminal(); break;
                }
                return;
            case ParseState.Charset:
                if (designateG1) graphicsG1 = value == '0';
                else graphicsG0 = value == '0';
                state = ParseState.Text;
                return;
            case ParseState.Csi:
                if (value is >= 0x40 and <= 0x7e)
                {
                    state = ParseState.Text;
                    ExecuteCsi((char)value);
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

    private void ExecuteCsi(char command)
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
                    for (int i = 0; i < Rows; i++) screen[i] = new Row(Columns, style);
                else if (values[0] == 0)
                {
                    ClearRange(screen[y].Edit(), x, Columns);
                    for (int i = y + 1; i < Rows; i++) screen[i] = new Row(Columns, style);
                }
                else if (values[0] == 1)
                {
                    for (int i = 0; i < y; i++) screen[i] = new Row(Columns, style);
                    ClearRange(screen[y].Edit(), 0, x + 1);
                }
                break;
            case 'K': ClearRange(screen[y].Edit(), values[0] == 0 ? x : 0, values[0] == 1 ? x + 1 : Columns); break;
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
                        for (int i = bottom - count + 1; i <= bottom; i++) screen[i] = new Row(Columns, style);
                    }
                    top = previous;
                }
                break;
            case 'r':
                int end = Math.Min(Rows, N(1, Rows)) - 1;
                if (first - 1 < end) { top = first - 1; bottom = end; x = 0; y = originMode ? top : 0; }
                break;
            case 'm': ApplyGraphicRendition(values); break;
            case 's': SaveCursor(); break;
            case 'u': RestoreSavedCursor(); break;
            case 'h': case 'l': foreach (int mode in values) SetMode(mode, dec, command == 'h'); break;
            case 'n':
                if (first == 5 && !dec) Reply?.Invoke("\x1b[0n");
                if (first == 6) Reply?.Invoke($"\x1b[{(dec ? "?" : "")}{y - minY + 1};{x + 1}R");
                break;
            case 'c': if (!dec) Reply?.Invoke("\x1b[?1;2c"); break;
        }
    }

    private void ApplyGraphicRendition(int[] values)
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
                    normalCursor = CaptureCursor();
                    restoreNormalAttributes = mode == 1049;
                    screen = NewScreen(Columns, Rows);
                    x = y = 0;
                    wrapPending = false;
                }
                else if (!enabled && normal is not null)
                {
                    screen = normal;
                    normal = null;
                    if (restoreNormalAttributes) RestoreCursor(normalCursor);
                    else
                    {
                        x = Math.Min(normalCursor.X, Columns - 1);
                        y = Math.Min(normalCursor.Y, Rows - 1);
                        wrapPending = false;
                    }
                }
                top = 0; bottom = Rows - 1;
                break;
        }
    }

    private CursorState CaptureCursor() => new(x, y, style, graphicsG0, graphicsG1, useG1, wrapPending);
    private void SaveCursor() => savedCursor = CaptureCursor();
    private void RestoreSavedCursor() => RestoreCursor(savedCursor);

    private void RestoreCursor(CursorState cursor)
    {
        x = Math.Min(cursor.X, Columns - 1);
        y = Math.Min(cursor.Y, Rows - 1);
        (style, graphicsG0, graphicsG1, useG1) = (cursor.Style, cursor.G0, cursor.G1, cursor.UseG1);
        wrapPending = autoWrap && cursor.WrapPending && x == Columns - 1;
    }
    private void ResetTerminal()
    {
        normal = null; x = y = top = 0; bottom = Rows - 1;
        style = new(-1, -1); screen = NewScreen(Columns, Rows);
        savedCursor = new(0, 0, style, false, false, false, false);
        autoWrap = CursorVisible = true;
        ApplicationCursor = BracketedPaste = originMode = insertMode = wrapPending = false;
        graphicsG0 = graphicsG1 = useG1 = designateG1 = false;
    }
}
