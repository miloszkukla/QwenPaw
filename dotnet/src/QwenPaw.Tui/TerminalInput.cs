using System.Text;

namespace QwenPaw.Tui;

/// <summary>Bracketed paste can straddle console reads. Its text must never trigger keys or decisions.</summary>
internal sealed class TerminalInput
{
    private const string Begin = "\x1b[200~";
    private const string End = "\x1b[201~";
    private const int Limit = 2 * 1024 * 1024;
    private readonly List<ConsoleKeyInfo> _pending = [];
    private readonly StringBuilder _paste = new();
    private bool _pasting;
    private bool _overflow;
    private long _since;

    private static string Chars(ConsoleKeyInfo key) =>
        key.KeyChar == '[' && key.Modifiers.HasFlag(ConsoleModifiers.Alt) ? "\x1b[" :
        key.Key == ConsoleKey.Escape ? "\x1b" : key.KeyChar.ToString();

    internal async Task AcceptAsync(TerminalSession session, ConsoleKeyInfo key)
    {
        if (_pending.Count == 0 && key.Key != ConsoleKey.Escape &&
            !(key.KeyChar == '[' && key.Modifiers.HasFlag(ConsoleModifiers.Alt)))
        {
            if (_pasting) Append(Chars(key));
            else await session.KeyAsync(key);
            return;
        }

        _pending.Add(key);
        _since = Environment.TickCount64;
        var candidate = string.Concat(_pending.Select(Chars));
        var marker = _pasting ? End : Begin;
        if (!marker.StartsWith(candidate, StringComparison.Ordinal))
        {
            await FlushAsync(session);
            return;
        }
        if (candidate != marker) return;

        _pending.Clear();
        if (_pasting)
        {
            if (!_overflow) await session.PasteAsync(_paste.ToString());
            else session.PasteTooLarge();
            _paste.Clear();
            _overflow = false;
        }
        _pasting = !_pasting;
    }

    private void Append(string text)
    {
        if (_paste.Length + text.Length > Limit) _overflow = true;
        if (!_overflow) _paste.Append(text);
    }

    internal async Task<bool> FlushAsync(TerminalSession session, bool delay = false)
    {
        if (_pending.Count == 0 || (delay && (_pasting || Environment.TickCount64 - _since < 80))) return false;
        foreach (var key in _pending)
            if (_pasting) Append(Chars(key));
            else await session.KeyAsync(key);
        _pending.Clear();
        return true;
    }
}
