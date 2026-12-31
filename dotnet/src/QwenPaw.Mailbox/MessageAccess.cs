using System.Globalization;
using System.Text.Json.Serialization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace QwenPaw.Mailbox;

internal sealed record MailEnvelope(string Folder, string Uid,
    [property: JsonPropertyName("uidvalidity")] uint UidValidity, DateTimeOffset Date, string Subject,
    string From, string[] To, string[] Cc, string? MessageId, string? InReplyTo, string[] References,
    bool Read, bool Flagged, bool HasAttachments, long Size);

public sealed partial class MailboxService
{
    private static readonly FetchRequest Summary = new(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
        MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size |
        MessageSummaryItems.References | MessageSummaryItems.BodyStructure);

    private static async Task<IMailFolder[]> FoldersAsync(ImapClient client, CancellationToken token)
    {
        if (client.PersonalNamespaces.Count == 0)
            throw new MailboxException("No personal mail folders were found.");
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], false, token).ConfigureAwait(false);
        return folders.Where(f => f.Exists).Take(1000).ToArray();
    }

    private static async Task<IMailFolder> OpenFolderAsync(ImapClient client, string name, uint? validity, bool write,
        CancellationToken token)
    {
        var folder = name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? client.Inbox
            : await client.GetFolderAsync(name, token).ConfigureAwait(false);
        var actual = await folder.OpenAsync(write ? FolderAccess.ReadWrite : FolderAccess.ReadOnly, token)
            .ConfigureAwait(false);
        if (write && actual != FolderAccess.ReadWrite)
            throw new MailboxException("This folder is read-only.");
        if (validity != null && folder.UidValidity != validity)
            throw new MailboxException("UID validity changed. List the folder again before acting.");
        return folder;
    }

    private static async Task<IMailFolder> EnsureFolderAsync(ImapClient client, string name, CancellationToken token)
    {
        if (name.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
            return client.Inbox;
        var existing = await FoldersAsync(client, token).ConfigureAwait(false);
        if (existing.FirstOrDefault(f => f.FullName == name) is { } found)
            return found;
        var parent = client.GetFolder(client.PersonalNamespaces[0]);
        string[] levels = name.Split(parent.DirectorySeparator);
        if (levels.Length > 10 || levels.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            throw new MailboxException("Choose a valid personal folder name.");
        foreach (var level in levels)
        {
            var path = parent.FullName == "" ? level : parent.FullName + parent.DirectorySeparator + level;
            parent = existing.FirstOrDefault(f => f.FullName == path)
                ?? await parent.CreateAsync(level, true, token).ConfigureAwait(false)
                ?? throw new MailboxException("The selected mailbox folder could not be created.");
        }
        return parent;
    }

    private static MailEnvelope Envelope(IMailFolder folder, IMessageSummary summary)
    {
        var value = summary.Envelope ?? throw new MailboxException("A message envelope was unavailable.");
        var flags = summary.Flags ?? MessageFlags.None;
        return new(folder.FullName, summary.UniqueId.Id.ToString(CultureInfo.InvariantCulture), folder.UidValidity,
            value.Date ?? summary.InternalDate ?? DateTimeOffset.UnixEpoch, Clip(value.Subject, 1024),
            value.From.Mailboxes.FirstOrDefault()?.Address ?? "", Addresses(value.To), Addresses(value.Cc),
            value.MessageId, value.InReplyTo, summary.References?.TakeLast(64).ToArray() ?? [],
            flags.HasFlag(MessageFlags.Seen), flags.HasFlag(MessageFlags.Flagged),
            summary.Body != null && summary.Attachments.Any(), summary.Size ?? 0);
    }

    private static string[] Addresses(InternetAddressList list) =>
        list.Mailboxes.Select(m => m.Address).Take(100).ToArray();

    private static string Clip(string? value, int limit) => value == null ? "" : value.Length <= limit
        ? value : value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];

    private static async Task<MailEnvelope[]> FetchAsync(IMailFolder folder, IList<UniqueId> ids,
        CancellationToken token)
    {
        var messages = new List<MailEnvelope>();
        foreach (var batch in ids.Chunk(100))
        {
            var results = await folder.FetchAsync(batch, Summary, token).ConfigureAwait(false);
            foreach (var summary in results)
                if (summary.Envelope != null && batch.Contains(summary.UniqueId))
                    messages.Add(Envelope(folder, summary));
        }
        return messages.ToArray();
    }

    private async Task<object> ListAsync(IMailFolder folder, MailCall call, CancellationToken token)
    {
        bool local = false;
        MailEnvelope[] messages;
        if (call.Name == "list_messages")
        {
            int end = folder.Count - 1 - call.Offset;
            int start = Math.Max(0, end - call.Limit + 1);
            if (end < 0)
                messages = [];
            else
            {
                var results = await folder.FetchAsync(start, end, Summary, token).ConfigureAwait(false);
                messages = results.Where(s => s.Index >= start && s.Index <= end && s.Envelope != null)
                    .OrderByDescending(s => s.Index).Select(s => Envelope(folder, s)).ToArray();
            }
        }
        else
        {
            SearchQuery query = SearchQuery.All;
            if (call.Date("since") is { } since)
                query = query.And(SearchQuery.DeliveredAfter(since));
            if (call.Date("before") is { } before)
                query = query.And(SearchQuery.DeliveredBefore(before));
            var text = call.Get("keyword");
            var sender = call.Get("from_address");
            if (text != null && _provider.SupportsTextSearch)
                query = query.And(SearchQuery.MessageContains(text));
            if (sender != null && _provider.SupportsSenderSearch)
                query = query.And(SearchQuery.FromContains(sender));

            local = text != null && !_provider.SupportsTextSearch || sender != null && !_provider.SupportsSenderSearch;
            var ids = await folder.SearchAsync(query, token).ConfigureAwait(false);
            var results = await FetchAsync(folder, ids.TakeLast(local ? 500 : call.Limit).ToArray(), token)
                .ConfigureAwait(false);
            messages = results
                .Where(m => sender == null || _provider.SupportsSenderSearch ||
                    m.From.Contains(sender, StringComparison.OrdinalIgnoreCase))
                .Where(m => text == null || _provider.SupportsTextSearch ||
                    m.Subject.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => MailCall.ParseUid(m.Uid)).Take(call.Limit).ToArray();
        }
        return new { folder = folder.FullName, uidvalidity = folder.UidValidity, messages, local_envelope_filter = local };
    }

    private sealed class TransferLimit(long maximum) : ITransferProgress
    {
        public void Report(long transferred, long totalSize) => Report(Math.Max(transferred, totalSize));
        public void Report(long transferred)
        {
            if (transferred > maximum)
                throw new MailboxException("The selected message is too large.");
        }
    }

    private static async Task<MimeMessage> ReadMessageAsync(IMailFolder folder, uint uid, CancellationToken token,
        bool preview = false)
    {
        int maximum = preview ? 64 * 1024 : 20 * 1024 * 1024;
        await using var stream = await folder.GetStreamAsync(new UniqueId(uid), 0, preview ? maximum : maximum + 1,
            token, new TransferLimit(maximum)).ConfigureAwait(false);
        if (stream.CanSeek && stream.Length > maximum)
            throw new MailboxException("The selected message is too large.");
        return await MimeMessage.LoadAsync(stream, token).ConfigureAwait(false);
    }
}
