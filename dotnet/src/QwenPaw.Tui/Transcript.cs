using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Tui;

internal readonly record struct Strip(string Text, Tone Tone = Tone.Body);

internal sealed class Transcript
{
    // Static pixel lettering from the upstream WelcomeMessage.
    private static readonly string[] Logo =
    [
        " ███████                              ████████    O O O",
        "███   ███ ███   ███  ██████  ███████  ███   ███  ███████  ███   ███",
        "███   ███ ███   ███ ███  ███ ███  ███ ███   ███ ███   ███ ███   ███",
        "███   ███ ███ █ ███ ████████ ███  ███ █████████ ███   ███ ███ █ ███",
        "███ █ ███ █████████ ███      ███  ███ ███       ███   ███ █████████",
        " ███████   ███ ███   ██████  ███  ███ ███        █████ ██  ███ ███",
        "     ████"
    ];

    private (IReadOnlyList<StoredMessage> History, int Width, bool Inspect, bool Hide, string? Partial) _cache;
    private readonly List<Strip> _saved = [];
    private long? _head;
    private string? _previousInfo;
    private int _total;

    private static void Put(List<Strip> rows, string body, int width, Tone tone = Tone.Body, string margin = "   ")
    {
        foreach (var line in TerminalText.Wrap(TerminalText.Clean(body), width - margin.Length))
            rows.Add(new(margin + line.Text, tone));
    }

    private static void Message(List<Strip> rows, ChatMessage message, int width, bool inspect, bool hide,
        HashSet<string>? completed = null, long? seq = null)
    {
        var prefix = inspect && seq.HasValue ? $"#{seq}  " : "";
        var text = EvictionIndex.VisibleText(message);
        if (message.Role == Role.Tool)
        {
            if (hide) return;
            var state = message.IsError ? "Failed" : "Done";
            rows.Add(new($"   {prefix}{state}  ·  {message.ToolName ?? "Tool"}",
                message.IsError ? Tone.Error : Tone.Success));
            if (inspect) Put(rows, text, width, message.IsError ? Tone.Error : Tone.Subtle, "     ");
            return;
        }

        var calls = message.ToolCalls ?? [];
        var visible = calls.Where(c => !hide || completed?.Contains(c.Id) != true).ToArray();
        if (visible.Length == 0 && text.Length == 0 && message.Attachments is not { Length: > 0 } &&
            (!inspect || string.IsNullOrEmpty(message.Reasoning))) return;
        var name = message.Role switch { Role.User => "You", Role.Assistant => "QwenPaw", _ => "System" };
        var tone = message.Role == Role.User ? Tone.Success : Tone.Accent;
        rows.Add(new(""));
        rows.Add(new($"  {prefix}{name}{(message.IsPartial ? "  ·  partial" : "")}", tone));
        if (inspect && !string.IsNullOrEmpty(message.Reasoning))
            Put(rows, "Reasoning · " + message.Reasoning, width, Tone.Subtle);
        if (text.Length != 0) Put(rows, text, width, message.IsError ? Tone.Error : Tone.Body);
        foreach (var file in message.Attachments ?? [])
            rows.Add(new($"   + {file.Name}  ·  {file.MediaType}", Tone.Subtle));
        foreach (var call in visible)
        {
            var pending = completed?.Contains(call.Id) != true;
            if (pending || inspect) rows.Add(new($"   › {call.Name}  ·  {call.Id}", Tone.Subtle));
            if (inspect || pending) Put(rows, call.Arguments, width, Tone.Subtle, "     ");
        }
    }

    private void Rebuild(TerminalSession session, int width, string? partial)
    {
        var key = (session.History, width, session.Inspect, session.ToolsHidden, partial);
        if (key == _cache) return;
        _cache = key;
        _saved.Clear();
        if (session.HasOlder) _saved.Add(new("  ↑ Page up for older messages", Tone.Subtle));
        var completed = session.History.Where(r => r.Message.ToolCallId != null)
            .Select(r => r.Message.ToolCallId!).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in session.History)
            if (entry.Message.Id != partial)
                Message(_saved, entry.Message, width, session.Inspect, session.ToolsHidden, completed, entry.Seq);
    }

    internal IEnumerable<Strip> Visible(TerminalSession session, int width, int height)
    {
        var draft = session.Snapshot?.Partial;
        Rebuild(session, width, draft?.Id);
        var tail = new List<Strip>();
        if (draft != null) Message(tail, draft, width, session.Inspect, session.ToolsHidden);
        if (session.History.Count == 0 && tail.Count == 0 && session.Info == null)
        {
            if (width >= 73 && height >= 13)
            {
                tail.Add(new(""));
                foreach (var row in Logo) tail.Add(new("   " + row, Tone.Accent));
            }
            else tail.Add(new("  QwenPaw", Tone.Accent));
            tail.Add(new(""));
            tail.Add(new("   What would you like to work on?"));
            tail.Add(new("   /resume   Open a previous chat", Tone.Subtle));
            tail.Add(new("   /help     Commands and shortcuts", Tone.Subtle));
        }

        var beforeInfo = tail.Count;
        if (session.Info != null)
        {
            tail.Add(new(""));
            Put(tail, session.Info, width, Tone.Accent);
        }

        var total = _saved.Count + tail.Count;
        var first = session.History.FirstOrDefault()?.Seq;
        if (session.Info != _previousInfo && session.Info != null)
            session.Offset = Math.Max(0, tail.Count - beforeInfo - height);
        else if (session.Offset > 0 && first == _head)
            session.Offset += total - _total;
        _previousInfo = session.Info;
        _head = first;
        _total = total;
        session.PageRows = height;
        session.MaxOffset = Math.Max(0, total - height);
        session.Offset = Math.Clamp(session.Offset, 0, session.MaxOffset);
        var start = Math.Max(0, total - session.Offset - height);
        for (var i = start; i < start + height; i++)
            yield return i < _saved.Count ? _saved[i] : i < total ? tail[i - _saved.Count] : new("");
    }
}
