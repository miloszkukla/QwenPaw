namespace QwenPaw.Tui;

internal sealed record Choice(string Id, string Label);

internal sealed class Picker(string title, Choice[] choices)
{
    private readonly DraftEditor _filter = new();
    private readonly Choice[] _choices = choices;

    internal string Title => title;
    internal string Query => _filter.Text;
    internal int Index { get; private set; }
    internal Choice[] Items { get; private set; } = choices;
    internal Choice? Selected => Items.ElementAtOrDefault(Index);

    internal void Key(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow: Index--; break;
            case ConsoleKey.DownArrow: Index++; break;
            case ConsoleKey.PageUp: Index -= 8; break;
            case ConsoleKey.PageDown: Index += 8; break;
            case ConsoleKey.Home: Index = 0; break;
            case ConsoleKey.End: Index = Items.Length - 1; break;
            default:
                if (Query.Length >= 100 && key.Key != ConsoleKey.Backspace) return;
                _filter.Key(key, 100);
                Index = 0;
                Items = _choices.Where(c => c.Label.Contains(Query, StringComparison.OrdinalIgnoreCase) ||
                    c.Id.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToArray();
                break;
        }
        Index = Math.Clamp(Index, 0, Math.Max(0, Items.Length - 1));
    }
}
