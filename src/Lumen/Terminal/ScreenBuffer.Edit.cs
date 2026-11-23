namespace Lumen.Terminal;

public sealed partial class ScreenBuffer
{
    public void SetScrollRegion(int top, int bottom)
    {
        top = Math.Clamp(top, 0, Rows - 1);
        bottom = Math.Clamp(bottom, 0, Rows - 1);
        if (top >= bottom) return;
        _scrollTop = top;
        _scrollBottom = bottom;
        CursorRow = OriginMode ? top : 0;
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void SetCursor(int row, int col)
    {
        int minRow = OriginMode ? _scrollTop : 0;
        int maxRow = OriginMode ? _scrollBottom : Rows - 1;
        CursorRow = Math.Clamp(row, minRow, maxRow);
        CursorCol = Math.Clamp(col, 0, Columns - 1);
        _pendingWrap = false;
    }

    public void MoveCursor(int deltaRow, int deltaCol)
    {
        int minRow = OriginMode ? _scrollTop : 0;
        int maxRow = OriginMode ? _scrollBottom : Rows - 1;
        CursorRow = Math.Clamp(CursorRow + deltaRow, minRow, maxRow);
        CursorCol = Math.Clamp(CursorCol + deltaCol, 0, Columns - 1);
        _pendingWrap = false;
    }

    public void CarriageReturn()
    {
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void Backspace()
    {
        if (CursorCol > 0) CursorCol--;
        _pendingWrap = false;
    }

    public void Tab(int count = 1)
    {
        for (int n = 0; n < count; n++)
        {
            int next = Columns - 1;
            for (int i = CursorCol + 1; i < Columns; i++)
            {
                if (_tabStops[i])
                {
                    next = i;
                    break;
                }
            }
            CursorCol = next;
        }
        _pendingWrap = false;
    }

    public void BackTab(int count = 1)
    {
        for (int n = 0; n < count; n++)
        {
            int prev = 0;
            for (int i = CursorCol - 1; i >= 0; i--)
            {
                if (_tabStops[i])
                {
                    prev = i;
                    break;
                }
            }
            CursorCol = prev;
        }
        _pendingWrap = false;
    }

    public void SetTabStop()
    {
        if (CursorCol >= 0 && CursorCol < Columns) _tabStops[CursorCol] = true;
    }

    public void ClearTabStops(int mode)
    {
        if (mode == 0)
        {
            if (CursorCol >= 0 && CursorCol < Columns) _tabStops[CursorCol] = false;
        }
        else if (mode == 3)
        {
            Array.Clear(_tabStops);
        }
    }

    public void LineFeed()
    {
        // LNM (mode 20): a line feed also returns to column 0.
        if (NewLineMode) CursorCol = 0;
        if (CursorRow == _scrollBottom)
        {
            ScrollUp(1);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
        _pendingWrap = false;
    }

    public void ReverseIndex()
    {
        if (CursorRow == _scrollTop)
        {
            ScrollDown(1);
        }
        else if (CursorRow > 0)
        {
            CursorRow--;
        }
        _pendingWrap = false;
    }

    public void NextLine()
    {
        CursorCol = 0;
        LineFeed();
    }

    public void ScrollUp(int count)
    {
        if (count <= 0) return;
        // CSI 99999 S must not loop 99999 times nor flood the scrollback.
        count = Math.Min(count, _scrollBottom - _scrollTop + 1);
        var screen = Screen;
        for (int n = 0; n < count; n++)
        {
            var removed = screen[_scrollTop];
            bool keep = !_altActive && _scrollTop == 0 && _scrollBottom == Rows - 1;
            if (keep) AddScrollback(removed);
            for (int r = _scrollTop; r < _scrollBottom; r++)
            {
                screen[r] = screen[r + 1];
            }

            if (keep)
            {
                screen[_scrollBottom] = new TerminalLine(Columns);
            }
            else
            {
                // The evicted line is not kept, so reuse it instead of allocating.
                removed.Clear();
                screen[_scrollBottom] = removed;
            }
        }
    }

    public void ScrollDown(int count)
    {
        if (count <= 0) return;
        count = Math.Min(count, _scrollBottom - _scrollTop + 1);
        var screen = Screen;
        for (int n = 0; n < count; n++)
        {
            var removed = screen[_scrollBottom];
            for (int r = _scrollBottom; r > _scrollTop; r--)
            {
                screen[r] = screen[r - 1];
            }
            removed.Clear();
            screen[_scrollTop] = removed;
        }
    }

    private void AddScrollback(TerminalLine line)
    {
        _scrollback.Add(line);
    }

    public void ClearScrollback() => _scrollback.Clear();

    public void Print(int codepoint)
    {
        // C1 controls are bytes, not glyphs; printing them used to draw boxes.
        if (codepoint is >= 0x80 and <= 0x9F) return;

        int width = TerminalText.Width(codepoint);
        if (width == 0)
        {
            AttachCombining(codepoint);
            return;
        }

        if (_pendingWrap)
        {
            MarkWrapped();
            CursorCol = 0;
            LineFeed();
        }

        if (width == 2 && CursorCol >= Columns - 1)
        {
            if (AutoWrap)
            {
                MarkWrapped();
                CursorCol = 0;
                LineFeed();
            }
            else
            {
                CursorCol = Math.Max(0, Columns - 2);
            }
        }

        if (InsertMode) InsertChars(width);

        var line = Screen[CursorRow];
        // Never overwrite half of a wide character and leave its partner behind.
        ClearCell(line, CursorCol);
        if (width == 2 && CursorCol + 1 < Columns) ClearCell(line, CursorCol + 1);

        var cell = new Cell
        {
            Rune = codepoint,
            Fg = _pen.Fg,
            Bg = _pen.Bg,
            Flags = _pen.Flags | (width == 2 ? CellFlags.Wide : CellFlags.None)
        };
        line.Cells[CursorCol] = cell;

        if (width == 2 && CursorCol + 1 < Columns)
        {
            line.Cells[CursorCol + 1] = new Cell
            {
                Rune = 0,
                Fg = _pen.Fg,
                Bg = _pen.Bg,
                Flags = _pen.Flags | CellFlags.WideTail
            };
        }

        int next = CursorCol + width;
        if (next >= Columns)
        {
            CursorCol = Columns - 1;
            _pendingWrap = AutoWrap;
        }
        else
        {
            CursorCol = next;
        }
    }

    private void MarkWrapped()
    {
        if (CursorRow >= 0 && CursorRow < Rows)
        {
            Screen[CursorRow].Wrapped = true;
        }
    }

    private const int MaxCombiningChars = 32;

    private void AttachCombining(int codepoint)
    {
        if (Columns <= 0) return;
        var line = Screen[CursorRow];

        // After printing in the last column the cursor is in the pending-wrap
        // state: the base character is still CursorCol, not CursorCol - 1.
        int col = _pendingWrap ? CursorCol : CursorCol - 1;
        col = Math.Clamp(col, 0, Columns - 1);

        // A combining mark after a wide glyph belongs to its head cell, not to the
        // invisible tail cell (where GetText would silently drop it).
        if ((line.Cells[col].Flags & CellFlags.WideTail) != 0 && col > 0) col--;

        var cell = line.Cells[col];
        string text = codepoint <= 0xFFFF
            ? ((char)codepoint).ToString()
            : char.ConvertFromUtf32(codepoint);
        string combined = cell.Combining is null ? text : cell.Combining + text;
        // Zalgo-style input must not grow a cell without bound.
        if (combined.Length > MaxCombiningChars) return;
        cell.Combining = combined;
        line.Cells[col] = cell;
    }

    public void PrintString(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                Print(char.ConvertToUtf32(ch, text[i + 1]));
                i++;
            }
            else
            {
                Print(ch);
            }
        }
    }

    public void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseInLine(0);
                for (int r = CursorRow + 1; r < Rows; r++) ClearLine(r, 0, Columns);
                break;
            case 1:
                for (int r = 0; r < CursorRow; r++) ClearLine(r, 0, Columns);
                EraseInLine(1);
                break;
            case 2:
                for (int r = 0; r < Rows; r++) ClearLine(r, 0, Columns);
                break;
            case 3:
                _scrollback.Clear();
                break;
        }
    }

    public void EraseInLine(int mode)
    {
        switch (mode)
        {
            case 0:
                ClearLine(CursorRow, CursorCol, Columns);
                break;
            case 1:
                ClearLine(CursorRow, 0, CursorCol + 1);
                break;
            case 2:
                ClearLine(CursorRow, 0, Columns);
                break;
        }
    }

    public void EraseChars(int count)
    {
        ClearLine(CursorRow, CursorCol, Math.Min(Columns, CursorCol + Math.Max(1, count)));
    }

    private void ClearLine(int row, int start, int end)
    {
        var line = Screen[Math.Clamp(row, 0, Rows - 1)];
        start = Math.Clamp(start, 0, Columns);
        end = Math.Clamp(end, 0, Columns);
        if (end <= start) return;

        // Do not leave half of a wide character behind at either edge.
        ClearCell(line, start);
        ClearCell(line, end - 1);

        var blank = new Cell { Rune = ' ', Bg = _pen.Bg };
        for (int c = start; c < end; c++)
        {
            line.Cells[c] = blank;
        }

        // A fully erased line is no longer a wrapped continuation of the next one;
        // keeping the flag would glue unrelated text together on the next reflow.
        if (start == 0 && end == Columns) line.Wrapped = false;
    }

    /// <summary>Clears a cell together with the other half of a wide character.</summary>
    private static void ClearCell(TerminalLine line, int col)
    {
        if (col < 0 || col >= line.Cells.Length) return;
        var cell = line.Cells[col];
        if ((cell.Flags & CellFlags.Wide) != 0 && col + 1 < line.Cells.Length &&
            (line.Cells[col + 1].Flags & CellFlags.WideTail) != 0)
        {
            line.Cells[col + 1] = Cell.Empty;
        }
        else if ((cell.Flags & CellFlags.WideTail) != 0 && col > 0 &&
                 (line.Cells[col - 1].Flags & CellFlags.Wide) != 0)
        {
            line.Cells[col - 1] = Cell.Empty;
        }
        line.Cells[col] = Cell.Empty;
    }

    /// <summary>
    /// Shifts can split a wide glyph from its tail; blank whatever is orphaned so
    /// the renderer never draws half a glyph or leaves a hole.
    /// </summary>
    private static void NormalizeWidePairs(TerminalLine line)
    {
        var cells = line.Cells;
        for (int c = 0; c < cells.Length; c++)
        {
            if ((cells[c].Flags & CellFlags.Wide) != 0)
            {
                if (c + 1 >= cells.Length || (cells[c + 1].Flags & CellFlags.WideTail) == 0)
                {
                    cells[c] = Cell.Empty;
                }
                else
                {
                    c++;
                }
            }
            else if ((cells[c].Flags & CellFlags.WideTail) != 0)
            {
                cells[c] = Cell.Empty;
            }
        }
    }

    public void InsertChars(int count)
    {
        if (count <= 0) return;
        var line = Screen[CursorRow];
        count = Math.Min(count, Columns - CursorCol);
        for (int c = Columns - 1; c >= CursorCol + count; c--)
        {
            line.Cells[c] = line.Cells[c - count];
        }
        var blank = new Cell { Rune = ' ', Bg = _pen.Bg };
        for (int c = CursorCol; c < CursorCol + count; c++) line.Cells[c] = blank;
        NormalizeWidePairs(line);
        _pendingWrap = false;
    }

    public void DeleteChars(int count)
    {
        if (count <= 0) return;
        var line = Screen[CursorRow];
        count = Math.Min(count, Columns - CursorCol);
        for (int c = CursorCol; c < Columns - count; c++)
        {
            line.Cells[c] = line.Cells[c + count];
        }
        var blank = new Cell { Rune = ' ', Bg = _pen.Bg };
        for (int c = Columns - count; c < Columns; c++) line.Cells[c] = blank;
        NormalizeWidePairs(line);
        _pendingWrap = false;
    }

    public void InsertLines(int count)
    {
        if (count <= 0 || CursorRow < _scrollTop || CursorRow > _scrollBottom) return;
        var screen = Screen;
        count = Math.Min(count, _scrollBottom - CursorRow + 1);
        for (int r = _scrollBottom; r >= CursorRow + count; r--)
        {
            screen[r] = screen[r - count];
        }
        for (int r = CursorRow; r < CursorRow + count; r++)
        {
            screen[r] = new TerminalLine(Columns);
        }
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void DeleteLines(int count)
    {
        if (count <= 0 || CursorRow < _scrollTop || CursorRow > _scrollBottom) return;
        var screen = Screen;
        count = Math.Min(count, _scrollBottom - CursorRow + 1);
        for (int r = CursorRow; r <= _scrollBottom - count; r++)
        {
            screen[r] = screen[r + count];
        }
        for (int r = _scrollBottom - count + 1; r <= _scrollBottom; r++)
        {
            screen[r] = new TerminalLine(Columns);
        }
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void SaveCursor()
    {
        var state = new CursorState
        {
            Row = CursorRow,
            Col = CursorCol,
            Pen = _pen,
            Origin = OriginMode,
            AutoWrap = AutoWrap
        };
        if (_altActive) _savedAlt = state;
        else _savedMain = state;
    }

    public void RestoreCursor()
    {
        var state = _altActive ? _savedAlt : _savedMain;
        if (state.Row == 0 && state.Col == 0 && state.Pen.Rune == 0) return;
        CursorRow = Math.Clamp(state.Row, 0, Rows - 1);
        CursorCol = Math.Clamp(state.Col, 0, Columns - 1);
        _pen = state.Pen;
        OriginMode = state.Origin;
        AutoWrap = state.AutoWrap;
        _pendingWrap = false;
    }

    public void EnterAltScreen(bool clear)
    {
        if (_altActive) return;
        _savedMain = new CursorState
        {
            Row = CursorRow,
            Col = CursorCol,
            Pen = _pen,
            Origin = OriginMode,
            AutoWrap = AutoWrap
        };
        _altActive = true;
        if (clear)
        {
            for (int r = 0; r < Rows; r++) _alt[r] = new TerminalLine(Columns);
        }
        CursorRow = 0;
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void ExitAltScreen()
    {
        if (!_altActive) return;
        _altActive = false;
        var state = _savedMain;
        CursorRow = Math.Clamp(state.Row, 0, Rows - 1);
        CursorCol = Math.Clamp(state.Col, 0, Columns - 1);
        _pen = state.Pen;
        OriginMode = state.Origin;
        AutoWrap = state.AutoWrap;
        _pendingWrap = false;
    }

    public void ResetPen()
    {
        _pen = Cell.Empty;
    }

}
