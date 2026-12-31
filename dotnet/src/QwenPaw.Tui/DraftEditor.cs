using System.Globalization;

namespace QwenPaw.Tui;

internal sealed class DraftEditor
{
    private char? _high;
    internal string Text { get; private set; } = "";
    internal int Cursor { get; private set; }

    internal void Set(string value)
    {
        _high = null;
        Text = value;
        Cursor = value.Length;
    }

    internal void Insert(string value)
    {
        if (value.Length > 1_000_000 - Text.Length)
            throw new ArgumentException("Message is too long. Attach a file or shorten the draft.");
        Text = Text.Insert(Cursor, value);
        Cursor += value.Length;
        if (Cursor < Text.Length) Cursor = Next(Previous(Cursor));
    }

    private int Previous(int index)
    {
        if (index <= 0) return 0;
        var start = Text.LastIndexOf('\n', index - 1) + 1;
        if (start == index) return index - 1;
        var previous = start;
        while (Next(previous) < index) previous = Next(previous);
        return previous;
    }

    private int Next(int index) => index >= Text.Length
        ? Text.Length : index + StringInfo.GetNextTextElementLength(Text, index);

    private int LineStart => Cursor == 0 ? 0 : Text.LastIndexOf('\n', Cursor - 1) + 1;
    private int LineEnd => Text.IndexOf('\n', Cursor) is var end && end >= 0 ? end : Text.Length;

    private int WordStart()
    {
        var index = Cursor;
        while (index > 0 && char.IsWhiteSpace(Text[index - 1])) index--;
        while (index > 0 && !char.IsWhiteSpace(Text[index - 1])) index--;
        if (index == 0) return 0;
        var previous = Previous(index);
        return Next(previous) == index ? index : previous;
    }

    private int WordEnd()
    {
        var index = Cursor;
        while (index < Text.Length && !char.IsWhiteSpace(Text[index])) index = Next(index);
        while (index < Text.Length && char.IsWhiteSpace(Text[index])) index = Next(index);
        return index;
    }

    private void Remove(int from, int to)
    {
        Text = Text.Remove(from, to - from);
        Cursor = from;
    }

    private void Vertical(int direction, int width)
    {
        var (lines, row, column) = Layout(width);
        var target = row + direction;
        if (target < 0 || target >= lines.Length) return;
        var line = lines[target];
        Cursor = line.Start;
        var end = Cursor + line.Text.Length;
        while (Cursor < end)
        {
            var next = Next(Cursor);
            if (TerminalText.Width(Text.AsSpan(line.Start, next - line.Start)) > column) break;
            Cursor = next;
        }
        if (target + 1 < lines.Length && Cursor == lines[target + 1].Start)
            Cursor = Previous(Cursor);
    }

    internal (TextLine[] Lines, int Row, int Column) Layout(int width)
    {
        var lines = TerminalText.Wrap(Text, width, cursorSpace: true).ToArray();
        var row = Array.FindLastIndex(lines, line => line.Start <= Cursor);
        var start = lines[row].Start;
        return (lines, row, TerminalText.Width(Text.AsSpan(start, Cursor - start)));
    }

    internal void Key(ConsoleKeyInfo key, int width)
    {
        var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var high = _high;
        _high = null;
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow: Cursor = control ? WordStart() : Previous(Cursor); break;
            case ConsoleKey.RightArrow: Cursor = control ? WordEnd() : Next(Cursor); break;
            case ConsoleKey.UpArrow: Vertical(-1, width); break;
            case ConsoleKey.DownArrow: Vertical(1, width); break;
            case ConsoleKey.Home: Cursor = control ? 0 : LineStart; break;
            case ConsoleKey.End: Cursor = control ? Text.Length : LineEnd; break;
            case ConsoleKey.A when control: Cursor = LineStart; break;
            case ConsoleKey.E when control: Cursor = LineEnd; break;
            case ConsoleKey.W when control: Remove(WordStart(), Cursor); break;
            case ConsoleKey.U when control: Remove(LineStart, Cursor); break;
            case ConsoleKey.K when control: Remove(Cursor, LineEnd); break;
            case ConsoleKey.Backspace: Remove(control ? WordStart() : Previous(Cursor), Cursor); break;
            case ConsoleKey.Delete: Remove(Cursor, control ? WordEnd() : Next(Cursor)); break;
            case ConsoleKey.Enter:
            case ConsoleKey.J when control: Insert("\n"); break;
            default:
                var c = key.KeyChar;
                if (char.IsHighSurrogate(c)) _high = c;
                else if (char.IsLowSurrogate(c) && high.HasValue) Insert(new string([high.Value, c]));
                else if (!char.IsControl(c) && !char.IsSurrogate(c)) Insert(TerminalText.Clean(c.ToString()));
                break;
        }
    }
}
