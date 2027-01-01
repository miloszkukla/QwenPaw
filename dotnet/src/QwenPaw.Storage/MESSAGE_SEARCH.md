# Desktop message search

Use the local profile owner's selected agent and the exact archive view for each request. The desktop supplies its usual text projection so hidden Scroll headlines stay out of matches and previews.

```csharp
var page = await store.SearchMessagesAsync(agentId, query, archived, chatId,
    before: cursor ?? long.MaxValue, limit: 30, cancellationToken: token,
    visibleText: EvictionIndex.VisibleText);
var hit = page.Hits.FirstOrDefault();
if (hit != null)
{
    var window = await store.HistoryAroundAsync(agentId, hit.Chat.Id, hit.MessageId,
        archived, before: 25, after: 25, cancellationToken: token);
    if (window != null)
        ShowHistory(window.Messages, window.AnchorIndex, window.HasPrevious, window.HasNext);
}
```

These are local storage queries for the desktop. They do not grant any model, channel, plugin or remote user access. Model-facing history recall still uses the existing Scroll authorization checks.

## Results and paging

- Search is a literal, ordinal case-insensitive match. Queries are trimmed and accept up to 256 UTF-16 code units. A blank query returns an empty page. Each matching message contributes one hit, even if it contains several matches.
- A null chat filter searches all chats in the selected agent and archive view. The optional display projection runs synchronously on a worker thread. It receives identity, role, time, text, partial status and context tag. Tool arguments, reasoning and attachment bodies are excluded. Without a projection, the query matches stored text.
- Results are newest first by durable sequence. Use `NextBefore` unchanged to continue the same search. Null means the end. An empty page may still have a continuation. Reset the cursor after changing the query, agent, archive view or chat filter.
- Each page returns up to 100 hits and inspects at most 2,048 eligible messages. Each read has a consistent SQLite snapshot. New replies cannot shift older results across the cursor. Restart the query to include changes to previously scanned text.
- `MatchStart` and `MatchLength` refer to the displayed snippet in UTF-16 code units. Snippets preserve grapheme boundaries around the match. If a single text element is too large to display, the preview retains only the matched Unicode scalars and clipping marks.

## Opening a result

`HistoryAroundAsync` rechecks agent, chat and archive state and returns null for a missing or inaccessible result. The selected message is at the zero-based `AnchorIndex` in chronological `Messages`. Choose 0–100 neighbors per side. The window stays contiguous, and `HasPrevious` and `HasNext` indicate available rows beyond either edge.

`Previous` and `Next` identify the nearest omitted messages in the same snapshot. Use the pointer’s `MessageId` as the next anchor. To read 30 earlier rows, request 29 before and zero after. Reverse those counts for a later page. Check that the returned anchor still matches both `Seq` and `MessageId` before displaying it. Replacing a conversation can reuse message IDs with different sequences.

Both operations budget 8 MiB of serialized message data per page. One larger message up to 64 MiB can occupy a page alone. Above 64 MiB search reports `SkippedLargeMessages` and a continuation when older rows remain. Opening such an anchor raises `InvalidDataException`. No attachment or message is silently truncated in an opened window.

Cancel outstanding reads when a user changes the search, conversation or profile. Both methods run on independent read-only SQLite connections. Cancelling a search leaves normal writes and other readers alone.
