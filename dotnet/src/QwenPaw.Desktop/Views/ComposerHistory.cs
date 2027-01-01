using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Views;

/// <summary>One focus session. Keep just one page of text, using exclusive SQLite sequences in both directions.</summary>
internal sealed class ComposerHistory(ChatSpec chat, string draft)
{
    internal const int PageSize = 20;
    internal readonly record struct Prompt(long Seq, string Text);
    internal delegate Task<Prompt[]> ReadPage(PawStore store, ChatSpec chat, long before, long after, CancellationToken token);

    private Prompt[] _page = [];
    private int _index;
    private long _before = long.MaxValue;

    internal bool AtDraft => _index == _page.Length;

    internal bool Matches(ChatSpec? current) => SameChat(chat, current);

    private static bool SameChat(ChatSpec expected, ChatSpec? current) =>
        current is { Archived: false, Channel: "console", Source: "chat", UserId: "local" } &&
        current.Id == expected.Id && current.AgentId == expected.AgentId && current.StorageId == expected.StorageId &&
        current.SessionId == expected.SessionId && current.CreatedAt == expected.CreatedAt;

    internal static Task<Prompt[]> ReadAsync(PawStore store, ChatSpec chat, long before, long after, CancellationToken token) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!SameChat(chat, store.GetChat(chat.Id)))
                throw new InvalidOperationException("The selected conversation changed.");
            token.ThrowIfCancellationRequested();
            var rows = store.Messages(chat.Id, before: before, after: after, limit: PageSize, userOnly: true, oldestFirst: after > 0);
            token.ThrowIfCancellationRequested();
            return rows.Select(row => new Prompt(row.Seq, row.Message.IsRequest && !row.Message.IsPartial
                ? row.Message.Text : "")).ToArray();
        }, token);

    // Null leaves native caret movement intact. Moving beyond the newest prompt restores the exact draft.
    internal async Task<string?> MoveAsync(bool older, PawStore store, ReadPage read, CancellationToken token)
    {
        if (!older && AtDraft) return null;
        for (int step = 0; step < 100; step++)
        {
            token.ThrowIfCancellationRequested();
            int next = _index + (older ? -1 : 1);
            if (next < 0 || next >= _page.Length)
            {
                long before = older && _page.Length != 0 ? _page[0].Seq : _before;
                long after = older ? 0 : _page[^1].Seq;
                var page = after >= before - 1 ? [] : await read(store, chat, before, after, token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (page.Length == 0)
                {
                    if (older) return null;
                    _index = _page.Length;
                    return draft;
                }
                // A prompt appended during navigation belongs to the next recall session.
                if (_page.Length == 0) _before = page[^1].Seq + 1;
                _page = page;
                next = older ? page.Length - 1 : 0;
            }
            _index = next;
            if (!string.IsNullOrWhiteSpace(_page[next].Text)) return _page[next].Text;
        }
        return null;
    }
}
