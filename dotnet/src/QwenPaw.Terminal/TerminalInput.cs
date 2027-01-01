using Avalonia.Input;

namespace QwenPaw.Terminal;

internal sealed record PastePayload(string Preview, string Wire, int Returns);

internal static class TerminalInput
{
    // Reject hidden command separators, bidi overrides, ESC (including bracketed-paste terminators),
    // C1 controls and TAB (completion can invoke shell logic even without a newline).
    internal static bool Printable(string value)
    {
        if (value.Length is 0 or > 16384) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e'
                or >= '\u2066' and <= '\u2069' or '\u200e' or '\u200f' or '\u061c') return false;
            if (char.IsSurrogate(c) && !char.IsSurrogatePair(value, i++)) return false;
        }
        return true;
    }

    internal static PastePayload? Paste(string? text, bool bracketed)
    {
        if (text == null || text.Length is 0 or > 16384) return null;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (!Printable(normalized.Replace('\n', ' '))) return null;
        int returns = normalized.Count(c => c == '\n');
        string wire = normalized.Replace('\n', '\r');
        if (bracketed) wire = "\u001b[200~" + wire + "\u001b[201~";
        return new(normalized, wire, returns);
    }

    internal static string? Encode(Key key, KeyModifiers modifiers, bool applicationCursor)
    {
        if ((modifiers & KeyModifiers.Meta) != 0) return null;
        if (modifiers == KeyModifiers.Control)
        {
            if (key is >= Key.A and <= Key.Z) return ((char)(1 + (int)key - (int)Key.A)).ToString();
            if (key == Key.Space) return "\0";
        }

        int mode = 1 + (modifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0) +
            (modifiers.HasFlag(KeyModifiers.Alt) ? 2 : 0) + (modifiers.HasFlag(KeyModifiers.Control) ? 4 : 0);
        string Cursor(char code) => mode == 1 ? (applicationCursor ? "\u001bO" : "\u001b[") + code :
            $"\u001b[1;{mode}{code}";
        string Special(int code) => mode == 1 ? $"\u001b[{code}~" : $"\u001b[{code};{mode}~";

        return key switch
        {
            Key.Enter => "\r",
            Key.Escape => "\u001b",
            Key.Back => OperatingSystem.IsWindows() ? "\b" : "\u007f",
            Key.Tab => modifiers.HasFlag(KeyModifiers.Shift) ? "\u001b[Z" : "\t",
            Key.Up => Cursor('A'), Key.Down => Cursor('B'),
            Key.Right => Cursor('C'), Key.Left => Cursor('D'),
            Key.Home => Cursor('H'), Key.End => Cursor('F'),
            Key.Insert => Special(2), Key.Delete => Special(3),
            Key.PageUp => Special(5), Key.PageDown => Special(6),
            Key.F1 => "\u001bOP", Key.F2 => "\u001bOQ", Key.F3 => "\u001bOR", Key.F4 => "\u001bOS",
            Key.F5 => Special(15), Key.F7 => Special(18), Key.F8 => Special(19),
            Key.F9 => Special(20), Key.F10 => Special(21), Key.F11 => Special(23), Key.F12 => Special(24),
            _ => null
        };
    }
}
