using System.Text;

namespace Lumen.Terminal;

public sealed partial class VtParser
{
    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        CsiParam,
        CsiIntermediate,
        CsiIgnore,
        Osc,
        OscEsc,
        DcsIgnore,
        DcsEsc,
        Charset
    }

    private readonly ScreenBuffer _b;
    private readonly int[] _params = new int[32];
    /// <summary>Group id per parameter: parameters joined by ':' share one group.</summary>
    private readonly int[] _paramGroup = new int[32];
    private int _paramCount;
    private int _paramGroupCount;
    private char _prefix;
    private char _intermediate;
    private char _charsetTarget;
    private State _state = State.Ground;
    private readonly StringBuilder _osc = new();
    private bool _g0Special;
    private bool _g1Special;
    private bool _shiftOut;
    private int _pendingHigh;
    private int _lastRune = ' ';
    /// <summary>Longest accepted OSC/DCS/APC payload before the string is dropped.</summary>
    private const int MaxStringLength = 8192;

    public VtParser(ScreenBuffer buffer)
    {
        _b = buffer;
    }

    public Action<string>? TitleChanged { get; set; }
    public Action<string>? Response { get; set; }
    public Action? Bell { get; set; }

    public ScreenBuffer Buffer => _b;

    public void Parse(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            switch (_state)
            {
                case State.Ground:
                    GroundChar(ch);
                    break;
                case State.Escape:
                    EscapeChar(ch);
                    break;
                case State.EscapeIntermediate:
                    EscapeIntermediateChar(ch);
                    break;
                case State.CsiEntry:
                case State.CsiParam:
                case State.CsiIntermediate:
                    CsiChar(ch);
                    break;
                case State.CsiIgnore:
                    if (ch == '\x1b') EnterEscape();
                    else if (ch >= 0x40 && ch <= 0x7E) _state = State.Ground;
                    break;
                case State.Osc:
                    OscChar(ch);
                    break;
                case State.OscEsc:
                    if (ch == '\\')
                    {
                        DispatchOsc();
                        break;
                    }
                    // ESC followed by anything else terminates the string: the
                    // escape byte belongs to a new sequence, not to the payload.
                    AbortString();
                    EnterEscape();
                    EscapeChar(ch);
                    break;
                case State.DcsIgnore:
                    if (ch == '\x18' || ch == '\x1a')
                    {
                        AbortString();
                        _state = State.Ground;
                    }
                    else if (ch == '\x1b') _state = State.DcsEsc;
                    else if (ch == '\a') _state = State.Ground;
                    break;
                case State.DcsEsc:
                    if (ch == '\x18' || ch == '\x1a')
                    {
                        AbortString();
                        _state = State.Ground;
                    }
                    else
                    {
                        _state = ch == '\\' ? State.Ground : State.DcsIgnore;
                    }
                    break;
                case State.Charset:
                    if (_charsetTarget == '(') _g0Special = ch == '0';
                    else if (_charsetTarget == ')') _g1Special = ch == '0';
                    _state = State.Ground;
                    break;
            }
        }

        // One cheap counter per parse replaces hashing every cell to detect that
        // the screen changed while a background reflow was running.
        _b.MarkMutated();
    }

    private void GroundChar(char ch)
    {
        if (ch == '\x1b')
        {
            EnterEscape();
            return;
        }
        if (ch < 0x20)
        {
            ExecuteControl(ch);
            return;
        }
        if (ch == '\x7f') return;

        if (char.IsHighSurrogate(ch))
        {
            _pendingHigh = ch;
            return;
        }
        if (char.IsLowSurrogate(ch) && _pendingHigh != 0)
        {
            int cp = char.ConvertToUtf32((char)_pendingHigh, ch);
            _pendingHigh = 0;
            Print(cp);
            return;
        }
        if (_pendingHigh != 0)
        {
            Print(_pendingHigh);
            _pendingHigh = 0;
        }
        Print(ch);
    }

    private void ExecuteControl(char ch)
    {
        switch (ch)
        {
            case '\a':
                Bell?.Invoke();
                break;
            case '\b':
                _b.Backspace();
                break;
            case '\t':
                _b.Tab();
                break;
            case '\n':
            case '\v':
            case '\f':
                _b.LineFeed();
                break;
            case '\r':
                _b.CarriageReturn();
                break;
            case '\x0e':
                _shiftOut = true;
                break;
            case '\x0f':
                _shiftOut = false;
                break;
            case '\x18':
            case '\x1a':
                _state = State.Ground;
                break;
        }
    }

    private void Print(int codepoint)
    {
        if (codepoint >= 0x5f && codepoint <= 0x7e && ActiveSpecialCharset)
        {
            codepoint = MapSpecial((char)codepoint);
        }
        _lastRune = codepoint;
        _b.Print(codepoint);
        _b.TotalPrinted++;
    }

    private bool ActiveSpecialCharset => _shiftOut ? _g1Special : _g0Special;

    private static char MapSpecial(char c) => c switch
    {
        '_' => ' ',
        '`' => '◆',
        'a' => '▒',
        'b' => '␉',
        'c' => '␌',
        'd' => '␍',
        'e' => '␊',
        'f' => '°',
        'g' => '±',
        'h' => '␤',
        'i' => '␋',
        'j' => '┘',
        'k' => '┐',
        'l' => '┌',
        'm' => '└',
        'n' => '┼',
        'o' => '⎺',
        'p' => '⎻',
        'q' => '─',
        'r' => '⎼',
        's' => '⎽',
        't' => '├',
        'u' => '┤',
        'v' => '┴',
        'w' => '┬',
        'x' => '│',
        'y' => '≤',
        'z' => '≥',
        '{' => 'π',
        '|' => '≠',
        '}' => '£',
        '~' => '·',
        _ => c
    };

    private void EnterEscape()
    {
        _state = State.Escape;
        _prefix = '\0';
        _intermediate = '\0';
        _osc.Clear();
    }

    /// <summary>Drops an unterminated string so one stray byte cannot freeze output.</summary>
    private void AbortString()
    {
        _osc.Clear();
    }

    private void EscapeChar(char ch)
    {
        switch (ch)
        {
            case '[':
                BeginCsi();
                return;
            case ']':
                _state = State.Osc;
                _osc.Clear();
                return;
            case 'P':
            case 'X':
            case '^':
            case '_':
                // DCS, SOS, PM and APC all carry an opaque payload that must be
                // ignored instead of being printed as text.
                _state = State.DcsIgnore;
                _osc.Clear();
                return;
            case '(':
            case ')':
                _charsetTarget = ch;
                _state = State.Charset;
                return;
            case '#':
                _intermediate = ch;
                _state = State.EscapeIntermediate;
                return;
            case '7':
                _b.SaveCursor();
                break;
            case '8':
                _b.RestoreCursor();
                break;
            case 'D':
                _b.LineFeed();
                break;
            case 'E':
                _b.NextLine();
                break;
            case 'M':
                _b.ReverseIndex();
                break;
            case 'H':
                _b.SetTabStop();
                break;
            case 'c':
                _b.Reset();
                _g0Special = false;
                _g1Special = false;
                _shiftOut = false;
                break;
            case '=':
            case '>':
                // Application keypad modes (DECKPAM/DECKPNM) are accepted but not
                // tracked: the key encoder always sends the same keypad sequences.
                break;
            case '\\':
                // Stray string terminator; nothing to do in ground state.
                break;
            case '\x1b':
                _state = State.Escape;
                return;
            default:
                if (ch >= 0x20 && ch <= 0x2f)
                {
                    _intermediate = ch;
                    _state = State.EscapeIntermediate;
                    return;
                }
                break;
        }
        _state = State.Ground;
    }

    private void EscapeIntermediateChar(char ch)
    {
        if (_intermediate == '#' && ch == '8')
        {
            FillAlignmentPattern();
            _state = State.Ground;
            return;
        }
        _state = ch == '\x1b' ? State.Escape : State.Ground;
    }

    private void FillAlignmentPattern()
    {
        for (int r = 0; r < _b.Rows; r++)
        {
            for (int c = 0; c < _b.Columns; c++)
            {
                _b.SetCursor(r, c);
                _b.Print('E');
            }
        }
        _b.SetCursor(0, 0);
    }

    private void BeginCsi()
    {
        _state = State.CsiEntry;
        _paramCount = 1;
        _params[0] = -1;
        _paramGroupCount = 0;
        _paramGroup[0] = 0;
        _prefix = '\0';
        _intermediate = '\0';
    }

    private void CsiChar(char ch)
    {
        if (ch == '\x1b')
        {
            EnterEscape();
            return;
        }
        if (ch == '\x18' || ch == '\x1a')
        {
            _state = State.Ground;
            return;
        }

        if (ch >= 0x40 && ch <= 0x7e)
        {
            DispatchCsi(ch);
            _state = State.Ground;
            return;
        }

        if (ch == '?' || ch == '>' || ch == '<' || ch == '=')
        {
            if (_state == State.CsiEntry)
            {
                _prefix = ch;
                return;
            }
            _state = State.CsiIgnore;
            return;
        }

        if (ch >= '0' && ch <= '9')
        {
            if (_state == State.CsiEntry) _state = State.CsiParam;
            if (_state == State.CsiParam)
            {
                int idx = _paramCount - 1;
                if (_params[idx] < 0) _params[idx] = 0;
                if (_params[idx] < 100000)
                {
                    _params[idx] = _params[idx] * 10 + (ch - '0');
                }
            }
            return;
        }

        if (ch == ';' || ch == ':')
        {
            if (_state == State.CsiEntry || _state == State.CsiParam)
            {
                _state = State.CsiParam;
                if (_paramCount < _params.Length)
                {
                    // ';' starts a new parameter, ':' keeps adding sub-parameters
                    // to the current one (SGR 4:3, 38:2::r:g:b, ...).
                    if (ch == ';') _paramGroupCount++;
                    _paramGroup[_paramCount] = _paramGroupCount;
                    _params[_paramCount++] = -1;
                }
            }
            return;
        }

        if (ch >= 0x20 && ch <= 0x2f)
        {
            _intermediate = ch;
            _state = State.CsiIntermediate;
            return;
        }

        if (_state != State.CsiIntermediate)
        {
            _state = State.CsiIgnore;
        }
    }

    private int Raw(int index) => index >= 0 && index < _paramCount ? _params[index] : -1;

    private int P(int index, int fallback)
    {
        int v = Raw(index);
        return v <= 0 ? fallback : v;
    }

    /// <summary>
    /// Rejects sequences whose private prefix or intermediate byte this parser
    /// does not implement. Without this, ESC[&gt;4;2m would be applied as SGR 4;2
    /// and ESC[?u would restore the cursor.
    /// </summary>
    private bool IsRecognizedCsi(char final)
    {
        if (_intermediate != '\0')
        {
            return final switch
            {
                'p' => _intermediate == '!',   // DECSTR
                'q' => _intermediate == ' ',   // DECSCUSR
                _ => false
            };
        }

        if (_prefix != '\0')
        {
            return _prefix switch
            {
                '?' => final is 'h' or 'l' or 'J' or 'K' or 'c',
                '>' => final == 'c',
                _ => false
            };
        }

        return true;
    }

    private bool IsGroupStart(int index) => index == 0 || _paramGroup[index] != _paramGroup[index - 1];

    /// <summary>Index just past the colon-joined parameters of this group.</summary>
    private int GroupEnd(int index)
    {
        int group = _paramGroup[index];
        int next = index + 1;
        while (next < _paramCount && _paramGroup[next] == group) next++;
        return next;
    }

    private void DispatchCsi(char final)
    {
        if (!IsRecognizedCsi(final)) return;

        switch (final)
        {
            case 'A':
                _b.MoveCursor(-P(0, 1), 0);
                break;
            case 'B':
                _b.MoveCursor(P(0, 1), 0);
                break;
            case 'C':
                _b.MoveCursor(0, P(0, 1));
                break;
            case 'D':
                _b.MoveCursor(0, -P(0, 1));
                break;
            case 'E':
                _b.MoveCursor(P(0, 1), 0);
                _b.CarriageReturn();
                break;
            case 'F':
                _b.MoveCursor(-P(0, 1), 0);
                _b.CarriageReturn();
                break;
            case 'G':
            case '`':
                _b.MoveCursor(0, P(0, 1) - 1 - _b.CursorCol);
                break;
            case 'H':
            case 'f':
                {
                    int row = P(0, 1) - 1;
                    int col = P(1, 1) - 1;
                    if (_b.OriginMode) row += _b.ScrollTop;
                    _b.SetCursor(row, col);
                    break;
                }
            case 'I':
                _b.Tab(P(0, 1));
                break;
            case 'J':
                _b.EraseInDisplay(Raw(0) <= 0 ? 0 : Raw(0));
                break;
            case 'K':
                _b.EraseInLine(Raw(0) <= 0 ? 0 : Raw(0));
                break;
            case 'L':
                _b.InsertLines(P(0, 1));
                break;
            case 'M':
                _b.DeleteLines(P(0, 1));
                break;
            case 'P':
                _b.DeleteChars(P(0, 1));
                break;
            case 'S':
                _b.ScrollUp(P(0, 1));
                break;
            case 'T':
                _b.ScrollDown(P(0, 1));
                break;
            case 'X':
                _b.EraseChars(P(0, 1));
                break;
            case 'Z':
                _b.BackTab(P(0, 1));
                break;
            case '@':
                _b.InsertChars(P(0, 1));
                break;
            case 'a':
                _b.MoveCursor(0, P(0, 1));
                break;
            case 'b':
                if (_lastRune > 0)
                {
                    int n = Math.Min(P(0, 1), 4096);
                    for (int i = 0; i < n; i++) _b.Print(_lastRune);
                }
                break;
            case 'c':
                // ESC[?1;2c is itself a CSI ? ... c reply. Answering it makes a
                // loopback/echoed line bounce the reply back and forth forever.
                if (_prefix == '>')
                {
                    Response?.Invoke("\x1b[>0;276;0c");
                }
                else if (_prefix == '\0' && Raw(0) <= 0)
                {
                    Response?.Invoke("\x1b[?1;2c");
                }
                break;
            case 'd':
                {
                    int row = P(0, 1) - 1;
                    if (_b.OriginMode) row += _b.ScrollTop;
                    _b.MoveCursor(row - _b.CursorRow, 0);
                    break;
                }
            case 'e':
                _b.MoveCursor(P(0, 1), 0);
                break;
            case 'g':
                _b.ClearTabStops(Raw(0) <= 0 ? 0 : Raw(0));
                break;
            case 'h':
                SetModes(true);
                break;
            case 'l':
                SetModes(false);
                break;
            case 'm':
                ApplySgr();
                break;
            case 'n':
                if (Raw(0) == 5) Response?.Invoke("\x1b[0n");
                else if (Raw(0) == 6)
                {
                    // With origin mode the report is relative to the scrolling region.
                    int row = _b.OriginMode ? _b.CursorRow - _b.ScrollTop : _b.CursorRow;
                    Response?.Invoke($"\x1b[{row + 1};{_b.CursorCol + 1}R");
                }
                break;
            case 'q':
                if (_intermediate == ' ')
                {
                    _b.CursorStyle = Math.Clamp(Raw(0), 0, 6);
                }
                break;
            case 'r':
                {
                    int top = P(0, 1) - 1;
                    int bottom = P(1, _b.Rows) - 1;
                    _b.SetScrollRegion(top, bottom);
                    break;
                }
            case 's':
                _b.SaveCursor();
                break;
            case 'u':
                _b.RestoreCursor();
                break;
            case 't':
                // Window manipulation (resize, iconify, ...) is ignored.
                break;
            case 'p':
                if (_intermediate == '!') SoftReset();
                break;
        }
    }
}
