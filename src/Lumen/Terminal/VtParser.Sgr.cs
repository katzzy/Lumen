using System.Text;

namespace Lumen.Terminal;

public sealed partial class VtParser
{
    private void SetModes(bool enabled)
    {
        // ESC[?1000;1006h sets several modes at once; only acting on the first
        // parameter leaves the mouse half configured.
        if (_prefix == '?')
        {
            for (int i = 0; i < _paramCount; i++) SetPrivateMode(Raw(i), enabled);
            return;
        }

        for (int i = 0; i < _paramCount; i++)
        {
            switch (Raw(i))
            {
                case 4:
                    _b.InsertMode = enabled;
                    break;
                case 20:
                    _b.NewLineMode = enabled;
                    break;
            }
        }
    }

    private void SetPrivateMode(int mode, bool enabled)
    {
        switch (mode)
        {
            case 1:
                _b.AppCursorKeys = enabled;
                break;
            case 3:
                _b.PreferredColumns = enabled ? 132 : 80;
                break;
            case 6:
                _b.OriginMode = enabled;
                _b.SetCursor(0, 0);
                break;
            case 7:
                _b.AutoWrap = enabled;
                break;
            case 12:
                // Cursor blink is not tracked; accepted so the rest of the mode
                // list in the same sequence still applies.
                break;
            case 25:
                _b.CursorVisible = enabled;
                break;
            case 47:
            case 1047:
                if (enabled) _b.EnterAltScreen(false);
                else _b.ExitAltScreen();
                break;
            case 1048:
                if (enabled) _b.SaveCursor();
                else _b.RestoreCursor();
                break;
            case 1049:
                if (enabled) _b.EnterAltScreen(true);
                else _b.ExitAltScreen();
                break;
            case 2004:
                _b.BracketedPaste = enabled;
                break;
            case 9:
                _b.MouseTracking = enabled ? MouseTrackingMode.X10 : MouseTrackingMode.None;
                break;
            case 1000:
                _b.MouseTracking = enabled ? MouseTrackingMode.Normal : MouseTrackingMode.None;
                break;
            case 1002:
                _b.MouseTracking = enabled ? MouseTrackingMode.Button : MouseTrackingMode.None;
                break;
            case 1003:
                _b.MouseTracking = enabled ? MouseTrackingMode.AnyEvent : MouseTrackingMode.None;
                break;
            case 1005:
                _b.MouseEncoding = enabled ? MouseEncodingMode.Utf8 : MouseEncodingMode.Default;
                break;
            case 1006:
                _b.MouseEncoding = enabled ? MouseEncodingMode.Sgr : MouseEncodingMode.Default;
                break;
        }
    }

    private void SoftReset()
    {
        _b.ResetPen();
        _b.AutoWrap = true;
        _b.InsertMode = false;
        _b.OriginMode = false;
        _b.AppCursorKeys = false;
        _b.CursorVisible = true;
        _b.MouseTracking = MouseTrackingMode.None;
        _b.MouseEncoding = MouseEncodingMode.Default;
        _b.NewLineMode = false;
        // DECSTR also returns the character set and paste mode to their defaults.
        _b.BracketedPaste = false;
        _g0Special = false;
        _g1Special = false;
        _shiftOut = false;
        _b.SetScrollRegion(0, _b.Rows - 1);
        _b.SetCursor(0, 0);
    }

    private void ApplySgr()
    {
        for (int i = 0; i < _paramCount; i++)
        {
            // Only the first parameter of a ':'-joined group is a code; the rest
            // are its sub-parameters (SGR 4:3, 38:2::r:g:b).
            if (!IsGroupStart(i)) continue;

            int p = Raw(i);
            if (p < 0) p = 0;
            switch (p)
            {
                case 0:
                    _b.ResetPen();
                    break;
                case 1:
                    _b.PenFlags |= CellFlags.Bold;
                    break;
                case 2:
                    _b.PenFlags |= CellFlags.Dim;
                    break;
                case 3:
                    _b.PenFlags |= CellFlags.Italic;
                    break;
                case 4:
                    // 4:0 turns the underline off, 4:3/4:4/4:5 are styles we do
                    // not render; none of them may be read as a separate code.
                    if (GroupEnd(i) > i + 1)
                    {
                        int style = Raw(i + 1);
                        if (style == 0) _b.PenFlags &= ~CellFlags.Underline;
                        else _b.PenFlags |= CellFlags.Underline;
                    }
                    else
                    {
                        _b.PenFlags |= CellFlags.Underline;
                    }
                    break;
                case 5:
                case 6:
                    _b.PenFlags |= CellFlags.Blink;
                    break;
                case 7:
                    _b.PenFlags |= CellFlags.Reverse;
                    break;
                case 8:
                    _b.PenFlags |= CellFlags.Hidden;
                    break;
                case 9:
                    _b.PenFlags |= CellFlags.Strike;
                    break;
                case 21:
                case 22:
                    _b.PenFlags &= ~(CellFlags.Bold | CellFlags.Dim);
                    break;
                case 23:
                    _b.PenFlags &= ~CellFlags.Italic;
                    break;
                case 24:
                    _b.PenFlags &= ~CellFlags.Underline;
                    break;
                case 25:
                    _b.PenFlags &= ~CellFlags.Blink;
                    break;
                case 27:
                    _b.PenFlags &= ~CellFlags.Reverse;
                    break;
                case 28:
                    _b.PenFlags &= ~CellFlags.Hidden;
                    break;
                case 29:
                    _b.PenFlags &= ~CellFlags.Strike;
                    break;
                case 38:
                    i = ApplyExtendedColor(i, true);
                    break;
                case 39:
                    _b.PenFg = 0;
                    break;
                case 48:
                    i = ApplyExtendedColor(i, false);
                    break;
                case 49:
                    _b.PenBg = 0;
                    break;
                default:
                    if (p >= 30 && p <= 37) _b.PenFg = _b.Palette.Colors[p - 30];
                    else if (p >= 40 && p <= 47) _b.PenBg = _b.Palette.Colors[p - 40];
                    else if (p >= 90 && p <= 97) _b.PenFg = _b.Palette.Colors[p - 90 + 8];
                    else if (p >= 100 && p <= 107) _b.PenBg = _b.Palette.Colors[p - 100 + 8];
                    break;
            }
        }
    }

    private int ApplyExtendedColor(int index, bool foreground)
    {
        int mode = Raw(index + 1);
        if (mode == 5)
        {
            int n = Math.Clamp(Raw(index + 2), 0, 255);
            uint color = _b.Palette.Colors[n];
            if (foreground) _b.PenFg = color;
            else _b.PenBg = color;
            return index + 2;
        }
        if (mode == 2)
        {
            int first = index + 2;
            // The colon form may carry a colour-space slot: 38:2::R:G:B.
            bool colonForm = index + 1 < _paramCount && _paramGroup[index + 1] == _paramGroup[index];
            if (colonForm && GroupEnd(index) - index >= 6) first = index + 3;

            int r = Math.Clamp(Raw(first), 0, 255);
            int g = Math.Clamp(Raw(first + 1), 0, 255);
            int b = Math.Clamp(Raw(first + 2), 0, 255);
            uint color = TerminalPalette.Pack(r, g, b);
            if (foreground) _b.PenFg = color;
            else _b.PenBg = color;
            return first + 2;
        }
        return index;
    }
}
