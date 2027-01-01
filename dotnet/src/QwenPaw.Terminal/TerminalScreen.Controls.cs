using System.Text;

namespace QwenPaw.Terminal;

internal sealed partial class TerminalScreen
{
    private enum State { Text, Escape, Intermediate, Csi, String, StringEscape }

    private State _state;
    private readonly int[] _args = new int[16];
    private int _last;
    private bool _osc, _private, _ignore, _first;

    internal void Feed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (char ch in text)
        {
            if (_high != 0)
            {
                char high = _high;
                _high = default;
                if (Rune.TryCreate(high, ch, out var pair))
                {
                    Print(pair);
                    continue;
                }
                Print(Rune.ReplacementChar);
            }

            // Do not buffer OSC, DCS, SOS, PM or APC payloads, even when oversized or fragmented.
            if (_state is State.String or State.StringEscape)
            {
                if (ch == '\u009c' || _osc && ch == '\a' || _state == State.StringEscape && ch == '\\')
                    _state = State.Text;
                else _state = ch == '\e' ? State.StringEscape : State.String;
                continue;
            }

            if (ch == '\e') { _state = State.Escape; continue; }
            if (ch is '\u0018' or '\u001a') { _state = State.Text; continue; }
            if (ch is >= '\u0080' and <= '\u009f')
            {
                Escape((char)(ch - 0x40));
                continue;
            }
            if (ch < ' ' || ch == '\u007f')
            {
                switch (ch)
                {
                    case '\r': Move(Active.Row, 0); break;
                    case '\n' or '\v' or '\f': Index(carriage: _newLine); break;
                    case '\b': Move(Active.Row, Active.Column - 1); break;
                    case '\t': Tab(1); break;
                }
                continue;
            }

            switch (_state)
            {
                case State.Escape: Escape(ch); break;
                case State.Intermediate:
                    if (ch is < ' ' or > '/') _state = State.Text;
                    break;
                case State.Csi: Parameter(ch); break;
                default:
                    if (char.IsHighSurrogate(ch)) _high = ch;
                    else Print(Rune.TryCreate(ch, out var rune) ? rune : Rune.ReplacementChar);
                    break;
            }
        }
    }

    private void Escape(char ch)
    {
        _state = State.Text;
        switch (ch)
        {
            case '[':
                _state = State.Csi;
                _last = _args[0] = 0;
                _ignore = _private = false;
                _first = true;
                break;
            case ']' or 'P' or 'X' or '^' or '_':
                _state = State.String;
                _osc = ch == ']';
                break;
            case >= ' ' and <= '/': _state = State.Intermediate; break;
            case '7': Save(); break;
            case '8': Restore(); break;
            case 'D': Index(); break;
            case 'E': Index(carriage: true); break;
            case 'M': Index(reverse: true); break;
            case 'c':
                Alternate(false);
                _visible = _wrap = true;
                _application = _paste = _origin = _insert = _newLine = false;
                Clear();
                break;
        }
    }

    private void Parameter(char ch)
    {
        if (ch is >= '@' and <= '~')
        {
            _state = State.Text;
            if (!_ignore) Command(ch);
            return;
        }
        if (_ignore) return;
        if (ch == '?' && _first) _private = true;
        else if (char.IsAsciiDigit(ch))
        {
            int value = _args[_last] * 10 + (ch - '0');
            if (value > 999999) _ignore = true;
            else _args[_last] = value;
        }
        else if (ch == ';' && _last + 1 < _args.Length) _args[++_last] = 0;
        else _ignore = true;
        _first = false;
    }

    private void Move(int row, int column)
    {
        var page = Active;
        page.WrapPending = false;
        page.Row = Math.Clamp(row, _origin ? page.Top : 0, _origin ? page.Bottom : Rows - 1);
        page.Column = Math.Clamp(column, 0, Columns - 1);
    }

    private void Tab(int count)
    {
        int first = count > 0 ? Active.Column / 8 : (Active.Column + 7) / 8;
        Move(Active.Row, (first + count) * 8);
    }

    private void Save()
    {
        Active.SavedRow = Active.Row;
        Active.SavedColumn = Active.Column;
    }

    private void Restore() => Move(Active.SavedRow, Active.SavedColumn);

    private void SetMode(int mode, bool enabled)
    {
        if (!_private)
        {
            if (mode == 4) _insert = enabled;
            if (mode == 20) _newLine = enabled;
            return;
        }
        switch (mode)
        {
            case 1: _application = enabled; break;
            case 6: _origin = enabled; Move(0, 0); break;
            case 7: _wrap = enabled; Active.WrapPending = false; break;
            case 25: _visible = enabled; break;
            case 1048:
                if (enabled) Save();
                else Restore();
                break;
            case 47 or 1047 or 1049:
                Alternate(enabled);
                break;
            case 2004: _paste = enabled; break;
        }
    }

    private void Command(char command)
    {
        if (command is 'h' or 'l')
        {
            for (int i = 0; i <= _last; i++) SetMode(_args[i], command == 'h');
            return;
        }
        if (_private) return;

        var page = Active;
        int n = Math.Max(1, _args[0]);
        int row = page.Row, col = page.Column;
        int home = _origin ? page.Top : 0;
        switch (command)
        {
            case 'A': Move(row - n, col); break;
            case 'B' or 'e': Move(row + n, col); break;
            case 'C' or 'a': Move(row, col + n); break;
            case 'D': Move(row, col - n); break;
            case 'E': Move(row + n, 0); break;
            case 'F': Move(row - n, 0); break;
            case 'G' or '\u0060': Move(row, n - 1); break;
            case 'd': Move(home + n - 1, col); break;
            case 'H' or 'f': Move(home + n - 1, _last == 0 ? 0 : _args[1] - 1); break;
            case 'I': Tab(n); break;
            case 'Z': Tab(-n); break;
            case 's': Save(); break;
            case 'u': Restore(); break;
            case 'J' or 'K' or 'X':
                page.WrapPending = false;
                if (command == 'X') Erase(page.Lines[row], col, Math.Min(Columns, col + n));
                else EraseArea(command == 'J', _args[0]);
                break;
            case '@' or 'P':
                page.WrapPending = false;
                ShiftCells(n, command == '@');
                break;
            case 'L' or 'M':
                if (row < page.Top || row > page.Bottom) break;
                page.WrapPending = false;
                Scroll(row, page.Bottom, n, command == 'M', false);
                break;
            case 'S' or 'T':
                page.WrapPending = false;
                Scroll(page.Top, page.Bottom, n, command == 'S', true);
                break;
            case 'r':
                int bottom = _last == 0 || _args[1] == 0 ? Rows : _args[1];
                if (n >= bottom || bottom > Rows) break;
                page.Top = n - 1;
                page.Bottom = bottom - 1;
                Move(0, 0);
                break;
        }
    }

    private void EraseArea(bool display, int mode)
    {
        if (mode == 3 && display && _alternate == null) ClearHistory();
        if (mode is < 0 or > 2) return;
        var page = Active;
        Erase(page.Lines[page.Row], mode == 0 ? page.Column : 0, mode == 1 ? page.Column + 1 : Columns);
        if (!display) return;
        if (mode != 0)
            for (int i = 0; i < page.Row; i++) Array.Clear(page.Lines[i]);
        if (mode != 1)
            for (int i = page.Row + 1; i < Rows; i++) Array.Clear(page.Lines[i]);
    }
}
