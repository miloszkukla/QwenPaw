using System.Globalization;
using System.Text;
using XenoAtom.Ansi;

namespace QwenPaw.Terminal;

internal sealed record ScreenFrame(string Text, int Caret, bool CursorVisible, bool BracketedPaste, bool ApplicationCursor);

internal sealed partial class TerminalScreen
{
    private const int Limit = 262144;
    private const int MaxDimension = 500;
    private const int MaxMarks = 16;

    // A wide glyph occupies a lead cell followed by one continuation cell of width -1.
    private readonly record struct Cell(Rune Rune, int Width, string? Marks = null);

    private sealed class Page(int rows, int columns)
    {
        internal readonly Cell[][] Lines = Enumerable.Range(0, rows).Select(_ => new Cell[columns]).ToArray();
        internal int Row, Column, SavedRow, SavedColumn, Top;
        internal int Bottom = rows - 1;
        internal bool WrapPending;

        internal void Reset()
        {
            foreach (var line in Lines) Array.Clear(line);
            Row = Column = SavedRow = SavedColumn = Top = 0;
            Bottom = Lines.Length - 1;
            WrapPending = false;
        }
    }

    private readonly Queue<string> _history = new();
    private int _historyLength;
    private Page _main;
    private Page? _alternate, _spare;
    private Page Active => _alternate ?? _main;
    private int Rows => Active.Lines.Length;
    private int Columns => Active.Lines[0].Length;
    internal TerminalSize Size => new(Rows, Columns);
    private bool _visible = true, _wrap = true;
    private bool _paste, _application, _origin, _insert, _newLine;
    private char _high;

    internal TerminalScreen(int rows, int columns)
    {
        ValidateSize(rows, columns);
        _main = new Page(rows, columns);
    }

    private static void ValidateSize(int rows, int columns)
    {
        if (rows is < 1 or > MaxDimension) throw new ArgumentOutOfRangeException(nameof(rows));
        if (columns is < 1 or > MaxDimension) throw new ArgumentOutOfRangeException(nameof(columns));
    }

    internal void Resize(int rows, int columns)
    {
        ValidateSize(rows, columns);
        if (Rows == rows && Columns == columns) return;
        _spare = null;
        _main = ResizePage(_main, rows, columns, true);
        if (_alternate != null) _alternate = ResizePage(_alternate, rows, columns, false);
    }

    private Page ResizePage(Page old, int rows, int columns, bool capture)
    {
        int lost = Math.Max(0, old.Row - rows + 1);
        if (capture)
            for (int i = 0; i < lost; i++) Remember(old.Lines[i]);
        var page = new Page(rows, columns)
        {
            Row = old.Row - lost, Column = Math.Min(old.Column, columns - 1),
            SavedRow = Math.Clamp(old.SavedRow - lost, 0, rows - 1),
            SavedColumn = Math.Min(old.SavedColumn, columns - 1)
        };
        if (old.WrapPending)
        {
            page.Column = Math.Min(old.Column + 1, columns - 1);
            page.WrapPending = old.Column + 1 >= columns;
        }
        for (int i = 0; i < rows && i + lost < old.Lines.Length; i++)
        {
            var line = old.Lines[i + lost];
            Array.Copy(line, page.Lines[i], Math.Min(columns, line.Length));
            if (page.Lines[i][^1].Width == 2) page.Lines[i][^1] = default;
        }
        return page;
    }

    internal void Clear()
    {
        // Clearing the view must not turn a fragmented control string back into printable text.
        ClearHistory();
        _main.Reset();
        _alternate?.Reset();
        _high = default;
    }

    private void Alternate(bool enabled)
    {
        if (enabled == (_alternate != null)) return;
        if (enabled)
        {
            _alternate = _spare ?? new Page(Rows, Columns);
            _spare = null;
        }
        else
        {
            _spare = _alternate;
            _alternate = null;
            _spare!.Reset();
        }
    }

    private void ClearHistory()
    {
        _history.Clear();
        _historyLength = 0;
    }

    private void Remember(Cell[] line)
    {
        var builder = new StringBuilder();
        AppendLine(builder, line, -1);
        var text = builder.ToString();
        _history.Enqueue(text);
        _historyLength += text.Length + 1;
        // A stream of blank lines should not create a quarter-million layout rows.
        while (_historyLength > Limit || _history.Count > 8192) _historyLength -= _history.Dequeue().Length + 1;
    }

    private static int End(Cell[] line)
    {
        int end = line.Length;
        while (end > 0 && line[end - 1].Width == 0) end--;
        return end;
    }

    private static int AppendLine(StringBuilder output, Cell[] line, int column)
    {
        Span<char> scalar = stackalloc char[2];
        int caret = -1;
        int end = Math.Max(End(line), column);
        for (int i = 0; i < end; i++)
        {
            if (column == i) caret = output.Length;
            var cell = line[i];
            if (cell.Width == 0) output.Append(' ');
            else if (cell.Width > 0)
            {
                if (cell.Rune.IsBmp) output.Append((char)cell.Rune.Value);
                else output.Append(scalar[..cell.Rune.EncodeToUtf16(scalar)]);
                output.Append(cell.Marks);
            }
        }
        return caret < 0 ? output.Length : caret;
    }

    internal ScreenFrame Snapshot()
    {
        var page = Active;
        var output = new StringBuilder();
        if (_alternate == null)
            foreach (string line in _history) output.Append(line).Append('\n');
        int last = Rows - 1;
        while (last > page.Row && End(page.Lines[last]) == 0) last--;
        int caret = 0;
        for (int row = 0; row <= last; row++)
        {
            if (row > 0) output.Append('\n');
            int position = AppendLine(output, page.Lines[row], row == page.Row
                ? page.Column + (page.WrapPending ? 1 : 0) : -1);
            if (row == page.Row) caret = position;
        }

        // Keep the cursor in the frame even for a screen full of combining marks.
        int start = Math.Clamp(output.Length - Limit, 0, caret);
        int end = Math.Min(output.Length, start + Limit);
        if (start > 0 && char.IsLowSurrogate(output[start])) start++;
        if (end < output.Length && char.IsLowSurrogate(output[end])) end--;
        return new ScreenFrame(output.ToString(start, end - start), caret - start, _visible, _paste, _application);
    }

    private static void Erase(Cell[] line, int first, int end)
    {
        if (first >= end) return;
        if (line[first].Width == -1) first--;
        if (end < line.Length && line[end].Width == -1) end++;
        Array.Clear(line, first, end - first);
    }

    private void ShiftCells(int count, bool insert)
    {
        var page = Active;
        var line = page.Lines[page.Row];
        int col = page.Column;
        count = Math.Min(count, Columns - col);
        if (insert)
        {
            if (line[col].Width == -1) Erase(line, col, col + 1);
            Erase(line, Columns - count, Columns);
            Array.Copy(line, col, line, col + count, Columns - col - count);
            Array.Clear(line, col, count);
        }
        else
        {
            Erase(line, col, col + count);
            Array.Copy(line, col + count, line, col, Columns - col - count);
            Array.Clear(line, Columns - count, count);
        }
    }

    private void Scroll(int top, int bottom, int count, bool up, bool capture)
    {
        var lines = Active.Lines;
        count = Math.Min(count, bottom - top + 1);
        int start = up ? top : bottom - count + 1;
        var removed = lines.AsSpan(start, count).ToArray();
        foreach (var line in removed)
        {
            if (capture && up && top == 0 && bottom == Rows - 1 && _alternate == null) Remember(line);
            Array.Clear(line);
        }
        Array.Copy(lines, up ? top + count : top, lines, up ? top : top + count, bottom - top + 1 - count);
        removed.CopyTo(lines, up ? bottom - count + 1 : top);
    }

    private void Index(bool reverse = false, bool carriage = false)
    {
        var page = Active;
        page.WrapPending = false;
        if (carriage) page.Column = 0;
        if (page.Row == (reverse ? page.Top : page.Bottom))
            Scroll(page.Top, page.Bottom, 1, !reverse, true);
        else page.Row = Math.Clamp(page.Row + (reverse ? -1 : 1), 0, Rows - 1);
    }

    private static int Width(Rune rune)
    {
        if (rune.IsAscii) return 1;
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return 0;
        Span<char> chars = stackalloc char[2];
        return Math.Min(2, AnsiText.GetVisibleWidth(chars[..rune.EncodeToUtf16(chars)], 8));
    }

    private void Print(Rune rune)
    {
        if (!rune.IsAscii && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return;
        var page = Active;
        int width = Width(rune);
        if (width <= 0)
        {
            var previous = page.Lines[page.Row];
            int i = page.WrapPending ? page.Column : page.Column - 1;
            if (i >= 0 && previous[i].Width == -1) i--;
            if (i >= 0 && previous[i].Width > 0 && (previous[i].Marks?.Length ?? 0) + rune.Utf16SequenceLength <= MaxMarks)
                previous[i] = previous[i] with { Marks = previous[i].Marks + rune.ToString() };
            return;
        }
        if (width > Columns) width = 1;
        if (_wrap && (page.WrapPending || page.Column + width > Columns)) Index(carriage: true);
        if (page.Column + width > Columns) return;
        if (_insert) ShiftCells(width, true);
        var line = page.Lines[page.Row];
        Erase(line, page.Column, page.Column + width);
        line[page.Column] = new Cell(rune, width);
        if (width == 2) line[page.Column + 1] = new Cell(default, -1);
        page.Column += width;
        page.WrapPending = page.Column == Columns && _wrap;
        if (page.Column == Columns) page.Column--;
    }
}
