using QwenPaw.Core;

namespace QwenPaw.Decisions;

internal sealed class SelectionSnapshot
{
    private readonly ChatMessage[] _original;
    internal ChatMessage[] Messages { get; }
    internal Dictionary<string, string> References { get; }

    private SelectionSnapshot(ChatMessage[] original, Dictionary<string, string> references)
    {
        _original = original;
        Messages = original.Select(message => message.ToolCalls == null
            ? message : message with { ToolCalls = message.ToolCalls.ToArray() }).ToArray();
        References = references;
    }

    // Freeze both the visible messages and mutable tool arrays before waiting for a shared local slot.
    internal static SelectionSnapshot? Capture(IReadOnlyList<ChatMessage> history,
        IReadOnlyDictionary<string, string> references)
    {
        try
        {
            var original = history.ToArray();
            if (original.Any(message => string.IsNullOrWhiteSpace(message.Id) || message.ToolCalls is { Length: > 128 }) ||
                original.Select(message => message.Id).Distinct(StringComparer.Ordinal).Count() != original.Length)
                return null;
            return new(original, new(references, StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    internal bool Current(IReadOnlyList<ChatMessage> history, IReadOnlyDictionary<string, string> references)
    {
        if (history.Count != _original.Length || references.Count != References.Count ||
            references.Any(pair => !References.TryGetValue(pair.Key, out string? value) || value != pair.Value))
            return false;
        for (int i = 0; i < _original.Length; i++)
            if (history[i] != _original[i] || Messages[i].ToolCalls is { } saved && !saved.SequenceEqual(history[i].ToolCalls!))
                return false;
        return true;
    }
}
