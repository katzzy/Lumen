using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

public sealed class TerminalView : FrameworkElement
{
    private const double Padding = 14, ScrollWidth = 13, FontSize = 14.5, CellHeight = 22;
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");
    private static readonly Typeface Normal = new(new FontFamily("Consolas, Microsoft YaHei UI, SimSun"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface Bold = new(Normal.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private readonly Brush Background = ThemeBrush("Surface", 0x19191c);
    private readonly Brush Selection = ThemeBrush("TerminalSelection", 0x5a4538);
    private readonly Brush Foreground = ThemeBrush("Ink", 0xefebe6);
    private readonly Brush Muted = ThemeBrush("Muted", 0xb3adb2);
    private readonly Brush FocusBrush = ThemeBrush("Accent", 0xe1b98a);
    private readonly Pen CursorPen;
    private static readonly int[] Palette = [0x1a1f29, 0xf4808a, 0x80d7aa, 0xe8c579, 0x8cacf9, 0xdca0ef,
        0x71d9dd, 0xe1e9f4, 0x75829a, 0xff9fa8, 0x9ee8be, 0xffdd9d, 0xa4bdff, 0xe9baf5, 0x97f0ed, 0xffffff];
    private readonly Dictionary<int, Brush> colors = new();
    private readonly Dictionary<(string, Brush, bool, bool), FormattedText> labels = new();
    private readonly Dictionary<long, Brush?> highlights = new();
    private (long Row, int Column)? anchor, caret;
    private Session? session;
    private long offset, drawnOffset;
    private bool hex;
    private int rows = 1, columns = 1;
    private double cellWidth = 8, pixelsPerDip = 1;
    private long revision = -1;
    private (Regex Match, Brush Brush)[] rules = [];
    private byte[] hexBytes = [];
    private long hexOffset;
    private (string Label, string Input, int Cursor, bool Bottom)? prompt;
    public bool Following { get; private set; } = true;
    public bool HasSelection => anchor.HasValue && caret.HasValue;
    public bool IsHex => hex;
    public long Offset => offset;
    public int VisibleRows => rows;
    public long DrawnRevision { get; private set; } = -1;

    public TerminalView()
    {
        CursorPen = new Pen(FocusBrush, 1);
        Focusable = true;
        ClipToBounds = true;
        InputMethod.SetIsInputMethodEnabled(this, true);
        IsKeyboardFocusWithinChanged += (_, _) => InvalidateVisual();
    }

    public void Bind(Session next, bool showHex, HighlightRule[]? highlights, long? viewOffset)
    {
        session = next;
        hex = showHex;
        rules = (highlights ?? []).Select(rule => (new Regex(rule.Pattern,
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(20)),
            (Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(rule.Color)))).ToArray();
        anchor = caret = null;
        Following = !viewOffset.HasValue;
        offset = viewOffset ?? 0;
        revision = -1;
        Resize();
        UpdateViewport(force: true);
    }

    public (long First, long Last) Bounds()
    {
        if (session is null) return (0, 0);
        if (hex)
        {
            long first = hexOffset / BytesPerRow;
            long end = (hexOffset + hexBytes.Length + BytesPerRow - 1) / BytesPerRow;
            return (first, Math.Max(first, end - rows));
        }
        lock (session.Terminal.Sync)
            return (session.Terminal.FirstRow, Math.Max(session.Terminal.FirstRow, session.Terminal.EndRow - rows));
    }

    public void UpdateViewport(bool force = false)
    {
        if (session is null) return;
        long latest = session.Revision;
        if (!force && latest == revision) return;
        revision = latest;
        if (hex) (hexOffset, hexBytes) = session.RecentBytes();
        var (first, last) = Bounds();
        offset = Following ? last : Math.Clamp(offset, first, last);
        highlights.Clear();
        InvalidateVisual();
    }

    public void ScrollTo(long row)
    {
        var (first, last) = Bounds();
        offset = Math.Clamp(row, first, last);
        Following = offset == last;
        InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Highlight(long row, int start, int end)
    {
        anchor = (row, start);
        caret = (row, end);
        ScrollTo(row - rows / 2);
    }

    public void SelectVisible()
    {
        anchor = (offset, 0);
        caret = (offset + rows - 1, columns - 1);
        InvalidateVisual();
    }

    public string SelectedText(bool visibleWhenEmpty = false)
    {
        if (session is null || (!HasSelection && !visibleWhenEmpty)) return "";
        var (first, last) = OrderedSelection();
        if (hex)
        {
            var text = new StringBuilder();
            for (long row = Math.Max(first.Row, hexOffset / BytesPerRow);
                 row <= Math.Min(last.Row, (hexOffset + hexBytes.Length) / BytesPerRow); row++)
            {
                if (text.Length > 0) text.AppendLine();
                string line = HexLine(row);
                int start = row == first.Row ? first.Column : 0;
                int end = row == last.Row ? last.Column + 1 : line.Length;
                if (start < line.Length) text.Append(line.AsSpan(start, Math.Max(0, Math.Min(end, line.Length) - start)));
            }
            return text.ToString();
        }
        return session.Terminal.Copy(first.Row, first.Column, last.Row, last.Column);
    }

    private ((long Row, int Column) First, (long Row, int Column) Last) OrderedSelection()
    {
        var start = anchor ?? (offset, 0);
        var end = caret ?? (offset + rows - 1, columns - 1);
        return start.CompareTo(end) <= 0 ? (start, end) : (end, start);
    }

    public void MoveSelection(Key key)
    {
        anchor ??= (offset, 0);
        var end = caret ?? anchor.Value;
        end = key switch
        {
            Key.Up => (end.Row - 1, end.Column),
            Key.Down => (end.Row + 1, end.Column),
            Key.Left => (end.Row, Math.Max(0, end.Column - 1)),
            Key.Right => (end.Row, Math.Min(columns - 1, end.Column + 1)),
            Key.Home => (end.Row, 0),
            Key.End => (end.Row, columns - 1),
            _ => end
        };
        var (first, last) = Bounds();
        caret = (Math.Clamp(end.Row, first, last + rows - 1), end.Column);
        if (caret.Value.Row < offset) ScrollTo(caret.Value.Row);
        else if (caret.Value.Row >= offset + rows) ScrollTo(caret.Value.Row - rows + 1);
        InvalidateVisual();
    }

    public event EventHandler? ViewportChanged;
    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalPeer(this);
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Resize();
    }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Resize();
    }

    private void Resize()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi != pixelsPerDip) { pixelsPerDip = dpi; labels.Clear(); }
        cellWidth = Label("M", Foreground, false, false).WidthIncludingTrailingWhitespace;
        columns = Math.Clamp((int)((ActualWidth - Padding * 2 - ScrollWidth) / cellWidth), 1, 400);
        rows = Math.Clamp((int)((ActualHeight - Padding * 2) / CellHeight), 1, 150);
        session?.ResizeTerminal(columns, rows);
        UpdateViewport(force: true);
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = new Rect(RenderSize);
        context.DrawRectangle(Background, null, bounds);
        context.PushClip(new RectangleGeometry(new Rect(Padding, 0, Math.Max(0, ActualWidth - Padding - ScrollWidth), ActualHeight)));
        drawnOffset = offset;
        if (session is not null)
        {
            var selected = OrderedSelection();
            if (hex)
            {
                for (int i = 0; i < rows; i++)
                {
                    string text = HexLine(offset + i);
                    PaintSelection(context, selected, offset + i, i);
                    if (text.Length != 0)
                        context.DrawText(Label(text, Foreground, false, false, cache: false), Position(0, i));
                }
            }
            else
            {
                var terminal = session.Terminal;
                long cursorRow;
                int cursorColumn;
                bool cursorVisible;
                Cell[][] visibleLines;
                lock (terminal.Sync)
                {
                    (drawnOffset, visibleLines) = terminal.Snapshot(offset, rows);
                    cursorRow = terminal.ScreenRow + terminal.CursorY;
                    cursorColumn = terminal.CursorX;
                    cursorVisible = terminal.CursorVisible;
                }
                for (int line = 0; line < visibleLines.Length; line++)
                {
                    long rowNumber = drawnOffset + line;
                    var cells = visibleLines[line];
                    Brush? highlight = RowHighlight(rowNumber, cells);
                    int limit = Math.Min(columns, cells.Length);
                    for (int i = 0; i < limit; i++)
                    {
                        var cell = cells[i];
                        int bg = cell.Style.Inverse ? cell.Style.Foreground : cell.Style.Background;
                        if (bg < 0 && !cell.Style.Inverse) continue;
                        context.DrawRectangle(ColorBrush(bg, cell.Style.Inverse ? Foreground : Background), null,
                            new Rect(Position(i, line), new Size(cellWidth + 0.25, CellHeight)));
                    }
                    PaintSelection(context, selected, rowNumber, line);
                    for (int i = 0; i < limit; i++)
                    {
                        var cell = cells[i];
                        if (string.IsNullOrEmpty(cell.Text) || (cell.Text == " " && !cell.Style.Underline)) continue;
                        int fg = cell.Style.Inverse ? cell.Style.Background : cell.Style.Foreground;
                        context.DrawText(Label(cell.Text, highlight ?? ColorBrush(fg, cell.Style.Inverse ? Background : Foreground),
                            cell.Style.Bold, cell.Style.Underline), Position(i, line));
                    }
                }
                long visible = cursorRow - drawnOffset;
                if (session.State == SessionState.Online && cursorVisible && visible >= 0 && visible < rows)
                {
                    Point point = Position(cursorColumn, (int)visible);
                    if (IsKeyboardFocused)
                        context.DrawRectangle(FocusBrush, null, new Rect(point.X, point.Y + CellHeight - 3, cellWidth, 2));
                    else
                        context.DrawRectangle(null, CursorPen, new Rect(point.X, point.Y + 1, cellWidth, CellHeight - 3));
                }
            }
        }
        if (prompt is { } local)
        {
            string[] lines = local.Label.Split('\n');
            int start = local.Bottom ? Math.Max(0, rows - lines.Length) : 0;
            for (int i = 0; i < lines.Length; i++)
            {
                var linePosition = Position(0, start + i);
                context.DrawRectangle(Background, null, new Rect(linePosition.X, linePosition.Y,
                    Math.Max(0, ActualWidth - Padding * 2 - ScrollWidth), CellHeight));
                string text = i == lines.Length - 1 ? lines[i] + local.Input : lines[i];
                context.DrawText(Label(text, i == lines.Length - 1 ? Foreground : Muted, false, false, cache: false), linePosition);
            }
            if (IsKeyboardFocused)
            {
                var position = Position(0, start + lines.Length - 1);
                string before = lines[^1] + local.Input[..local.Cursor];
                double width = Label(before, Foreground, false, false, cache: false).WidthIncludingTrailingWhitespace;
                context.DrawRectangle(FocusBrush, null, new Rect(position.X + width, position.Y + CellHeight - 3, cellWidth, 2));
            }
        }
        context.Pop();
        DrawnRevision = revision;
    }

    public void SetPrompt(string? label, string input = "", int cursor = 0, bool bottom = false)
    {
        (string, string, int, bool)? next = label is null ? null : (label, input, cursor, bottom);
        if (prompt == next) return;
        prompt = next;
        InvalidateVisual();
    }

    public string AutomationText()
    {
        string content = SelectedText(visibleWhenEmpty: true);
        return prompt is { } local ? content + Environment.NewLine + local.Label + local.Input : content;
    }

    private void PaintSelection(DrawingContext context, ((long Row, int Column) First, (long Row, int Column) Last) selection,
        long row, int line)
    {
        if (!HasSelection || row < selection.First.Row || row > selection.Last.Row) return;
        int start = row == selection.First.Row ? selection.First.Column : 0;
        int end = row == selection.Last.Row ? selection.Last.Column + 1 : columns;
        if (end <= start) return;
        context.DrawRectangle(Selection, null, new Rect(Position(start, line), new Size((end - start) * cellWidth, CellHeight)));
    }

    private Brush? RowHighlight(long row, Cell[] cells)
    {
        if (rules.Length == 0 || cells.Length == 0) return null;
        if (highlights.TryGetValue(row, out var cached)) return cached;
        string text = Terminal.Text(cells);
        Brush? result = null;
        foreach (var (regex, brush) in rules)
        {
            try { if (regex.IsMatch(text)) { result = brush; break; } }
            catch (RegexMatchTimeoutException) { }
        }
        if (highlights.Count >= 256) highlights.Clear();
        return highlights[row] = result;
    }

    private int BytesPerRow => columns >= 73 ? 16 : columns >= 42 ? 8 : 4;
    public int HexColumns => BytesPerRow;

    private string HexLine(long row)
    {
        int width = BytesPerRow;
        long start = row * width;
        if (start >= hexOffset + hexBytes.Length || hexBytes.Length == 0) return "";
        var text = new StringBuilder($"{start:X8}  ");
        var ascii = new StringBuilder(width);
        for (int i = 0; i < width; i++)
        {
            long index = start + i - hexOffset;
            if (index < 0 || index >= hexBytes.Length) { text.Append("   "); ascii.Append(' '); continue; }
            byte value = hexBytes[index];
            text.Append(value.ToString("X2")).Append(' ');
            ascii.Append(value is >= 32 and <= 126 ? (char)value : '·');
        }
        return text.Append("  ").Append(ascii).ToString();
    }

    private Point Position(int column, int row) => new(Padding + column * cellWidth, Padding + row * CellHeight);
    private (long Row, int Column) Hit(Point point) =>
        (drawnOffset + Math.Clamp((int)((point.Y - Padding) / CellHeight), 0, rows - 1),
         Math.Clamp((int)((point.X - Padding) / cellWidth), 0, columns - 1));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var cell = Hit(e.GetPosition(this));
        anchor = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && anchor.HasValue ? anchor : cell;
        caret = anchor == cell ? null : cell;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed && anchor.HasValue)
        {
            var position = e.GetPosition(this);
            if (position.Y < 0) ScrollTo(offset - 1);
            else if (position.Y > ActualHeight) ScrollTo(offset + 1);
            var end = Hit(position);
            caret = end == anchor ? null : end;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ScrollTo(offset - Math.Sign(e.Delta) * 3);
        e.Handled = true;
    }

    private FormattedText Label(string text, Brush brush, bool bold, bool underline, bool cache = true)
    {
        var key = (text, brush, bold, underline);
        if (cache && labels.TryGetValue(key, out var found)) return found;
        var label = new FormattedText(text, Culture, FlowDirection.LeftToRight, bold ? Bold : Normal,
            FontSize, brush, pixelsPerDip);
        if (underline) label.SetTextDecorations(TextDecorations.Underline);
        if (cache)
        {
            if (labels.Count >= 2048) labels.Clear();
            labels[key] = label;
        }
        return label;
    }

    private Brush ColorBrush(int color, Brush fallback)
    {
        if (color < 0) return fallback;
        if (colors.TryGetValue(color, out var found)) return found;
        int rgb;
        if (color >= 0x1000000) rgb = color & 0xffffff;
        else if (color < 16) rgb = Palette[color];
        else if (color >= 232) rgb = (8 + (color - 232) * 10) * 0x010101;
        else
        {
            int level(int part) => part == 0 ? 0 : 55 + part * 40;
            int index = color - 16;
            rgb = level(index / 36) << 16 | level(index / 6 % 6) << 8 | level(index % 6);
        }
        if (colors.Count >= 512) colors.Clear();
        return colors[color] = BrushFor(rgb);
    }

    private static Brush BrushFor(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static Brush ThemeBrush(string key, int fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? BrushFor(fallback);

    private sealed class TerminalPeer(TerminalView owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        protected override string GetClassNameCore() => nameof(TerminalView);
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
        public bool IsReadOnly => true;
        public string Value => owner.Dispatcher.Invoke(owner.AutomationText);
        public void SetValue(string value) => throw new InvalidOperationException("Terminal output is read-only.");
    }
}
