using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace QwenPaw.Mailbox;

public sealed partial class MailboxService
{
    private async Task<object> ThreadsAsync(MailCall call, CancellationToken token)
    {
        bool stats = call.Name == "get_mailbox_stats";
        int days = stats ? call.Int("days", 30, 1, 365) : 90;
        var store = new StateFile<ThreadIndex>(_stateDirectory, "threads");
        var previous = store.Read();
        using var client = await _transport.OpenAsync(token).ConfigureAwait(false);
        var folders = await FoldersAsync(client, token).ConfigureAwait(false);
        var sent = Special(folders, FolderAttributes.Sent, ["Sent", "Sent Items", "Sent Mail", "已发送", "已发送邮件"]);
        var selected = new List<IMailFolder> { client.Inbox };
        if (sent != null && !sent.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
            selected.Add(sent);

        var matches = new HashSet<(string Folder, string Uid)>();
        var next = new ThreadIndex();
        foreach (var folder in selected)
        {
            await folder.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);
            var prior = previous.Folders.GetValueOrDefault(folder.FullName);
            var cache = await SynchronizeAsync(folder, prior, days, stats ? 1000 : 500, token).ConfigureAwait(false);
            next.Folders[folder.FullName] = cache;
            if (call.Get("keyword") is { } keyword)
            {
                if (_provider.SupportsTextSearch)
                {
                    var found = await folder.SearchAsync(SearchQuery.MessageContains(keyword), token).ConfigureAwait(false);
                    var ids = found.Select(u => u.Id).ToHashSet();
                    foreach (var item in cache.Messages.Where(m => ids.Contains(MailCall.ParseUid(m.Uid))))
                        matches.Add((item.Folder, item.Uid));
                }
                else
                    foreach (var item in cache.Messages.Where(m => m.Subject.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                        matches.Add((item.Folder, item.Uid));
            }
        }
        token.ThrowIfCancellationRequested();
        if (stats)
            return next.Statistics(days, next.Conversations());

        // A failed deletion must not turn a changed membership into a reviewed snapshot.
        if (call.Name == "delete_thread")
        {
            var thread = next.Conversations().FirstOrDefault(t => t.Id == call["thread_id"])
                ?? throw new MailboxException("This thread is no longer available.");
            var old = previous.Conversations().FirstOrDefault(t => t.Id == thread.Id);
            if (old == null || !old.Messages.SequenceEqual(thread.Messages, MessageIdentity.Instance))
                throw new MailboxException("The selected conversation changed. Inspect it again before deleting.");
            var trash = Special(folders, FolderAttributes.Trash, ["Trash", "Deleted Messages", "Deleted Items", "已删除", "废纸篓"])
                ?? throw new MailboxException("No Trash folder was found.");
            return await TrashAsync(client, trash, thread, store, token).ConfigureAwait(false);
        }

        store.Update(state =>
        {
            state.Folders = next.Folders;
            if (call.Name == "update_thread")
            {
                if (!state.Conversations().Any(t => t.Id == call["thread_id"]))
                    throw new MailboxException("This thread is no longer available.");
                state.UpdateLabels(call["thread_id"], call.Many("add_labels"), call.Many("remove_labels"));
            }
            next = state;
        });
        var conversations = next.Conversations();
        if (call.Get("thread_id") is { } id)
        {
            var thread = conversations.FirstOrDefault(t => t.Id == id)
                ?? throw new MailboxException("This thread is no longer available.");
            if (call.Name == "update_thread")
                return thread.Summary();
            return new { thread_id = id, labels = thread.Labels, messages = thread.Messages };
        }

        var threads = conversations.Where(t => t.Matches(call));
        if (call.Name == "search_threads")
            threads = threads.Where(t => t.Messages.Any(m => matches.Contains((m.Folder, m.Uid))))
                .OrderByDescending(t => t.Messages.Count(m => matches.Contains((m.Folder, m.Uid))))
                .ThenByDescending(t => t.Latest);
        return new
        {
            threads = threads.Skip(call.Offset).Take(call.Limit).Select(t => t.Summary()),
            truncated = next.Folders.Values.Any(c => c.Truncated),
            local_subject_filter = call.Name == "search_threads" && !_provider.SupportsTextSearch
        };
    }

    private sealed class MessageIdentity : IEqualityComparer<MailEnvelope>
    {
        internal static readonly MessageIdentity Instance = new();
        public bool Equals(MailEnvelope? x, MailEnvelope? y) => x?.Folder == y?.Folder && x?.Uid == y?.Uid &&
            x?.UidValidity == y?.UidValidity && x?.MessageId == y?.MessageId;
        public int GetHashCode(MailEnvelope m) => HashCode.Combine(m.Folder, m.Uid, m.UidValidity, m.MessageId);
    }

    private static IMailFolder? Special(IMailFolder[] folders, FolderAttributes flag, string[] names) =>
        folders.FirstOrDefault(f => f.Attributes.HasFlag(flag)) ??
        folders.FirstOrDefault(f => names.Contains(f.Name, StringComparer.OrdinalIgnoreCase));

    private static async Task<FolderCache> SynchronizeAsync(IMailFolder folder, FolderCache? prior, int days, int cap,
        CancellationToken token)
    {
        var ids = await folder.SearchAsync(SearchQuery.DeliveredAfter(DateTime.UtcNow.Date.AddDays(-days)), token)
            .ConfigureAwait(false);
        var latest = ids.TakeLast(cap).ToArray();
        var previous = prior?.UidValidity == folder.UidValidity
            ? prior.Messages.ToDictionary(m => MailCall.ParseUid(m.Uid)) : [];
        var missing = latest.Where(u => !previous.ContainsKey(u.Id)).ToArray();
        var messages = (await FetchAsync(folder, missing, token).ConfigureAwait(false)).ToList();

        // Refresh flags and prune messages moved or removed elsewhere, without downloading cached envelopes.
        var flags = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags);
        foreach (var batch in latest.Where(u => previous.ContainsKey(u.Id)).Chunk(100))
        {
            var result = await folder.FetchAsync(batch, flags, token).ConfigureAwait(false);
            foreach (var item in result)
                if (batch.Any(u => u.Id == item.UniqueId.Id) && previous.TryGetValue(item.UniqueId.Id, out var cached) &&
                    item.Flags is { } state)
                    messages.Add(cached with
                    {
                        Read = state.HasFlag(MessageFlags.Seen), Flagged = state.HasFlag(MessageFlags.Flagged)
                    });
        }
        return new(folder.UidValidity, messages.OrderBy(m => MailCall.ParseUid(m.Uid)).ToArray(), ids.Count > cap);
    }

    private async Task<object> TrashAsync(ImapClient client, IMailFolder trash, Conversation thread,
        StateFile<ThreadIndex> store, CancellationToken token)
    {
        var moved = new List<MailEnvelope>();
        try
        {
            foreach (var group in thread.Messages.GroupBy(m => m.Folder))
            {
                var folder = await OpenFolderAsync(client, group.Key, group.First().UidValidity, true, token)
                    .ConfigureAwait(false);
                var recipients = group.ToDictionary(m => MailCall.ParseUid(m.Uid));
                var current = await CurrentAsync(folder, recipients.Keys.Select(u => new UniqueId(u)).ToArray(), token)
                    .ConfigureAwait(false);
                foreach (var item in current)
                {
                    await MoveAsync(client, folder, trash, item, token).ConfigureAwait(false);
                    moved.Add(recipients[item.UniqueId.Id]);
                }
            }
        }
        finally
        {
            if (moved.Count != 0)
                store.Update(state =>
                {
                    foreach (var folder in state.Folders.Keys.ToArray())
                    {
                        var cache = state.Folders[folder];
                        state.Folders[folder] = cache with
                        {
                            Messages = cache.Messages.Except(moved, MessageIdentity.Instance).ToArray()
                        };
                    }
                    if (moved.Count == thread.Messages.Length)
                        state.Labels.Remove(thread.Id);
                });
        }
        return new { thread_id = thread.Id, moved = moved.Count, trash = trash.FullName };
    }
}
