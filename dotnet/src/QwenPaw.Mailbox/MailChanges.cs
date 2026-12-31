using MailKit;
using MailKit.Net.Imap;

namespace QwenPaw.Mailbox;

public sealed partial class MailboxService
{
    private static async Task<IList<IMessageSummary>> CurrentAsync(IMailFolder folder, UniqueId[] ids, CancellationToken token)
    {
        var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate);
        var results = await folder.FetchAsync(ids, request, token).ConfigureAwait(false);
        var current = results.Where(m => ids.Any(id => id.Id == m.UniqueId.Id)).ToList();
        if (current.Count != ids.Length || ids.Any(id => !current.Any(m => m.UniqueId.Id == id.Id)))
            throw new MailboxException("A selected message no longer exists. List the folder again.");
        return current;
    }

    private async Task<object> ChangeAsync(ImapClient client, IMailFolder folder, MailCall call, CancellationToken token)
    {
        if (call.Name == "mark_messages")
        {
            var ids = call.Many("uids").Select(MailCall.ParseUid).Distinct().Select(id => new UniqueId(id)).ToArray();
            var flag = call["mark"] switch
            {
                "read" or "unread" => MessageFlags.Seen,
                "flagged" or "unflagged" => MessageFlags.Flagged,
                _ => throw new MailboxException("Choose read, unread, flagged, or unflagged.")
            };
            await CurrentAsync(folder, ids, token).ConfigureAwait(false);
            if (call["mark"] is "read" or "flagged")
                await folder.AddFlagsAsync(ids, flag, true, token).ConfigureAwait(false);
            else
                await folder.RemoveFlagsAsync(ids, flag, true, token).ConfigureAwait(false);
            return new { folder = folder.FullName, mark = call["mark"], count = ids.Length };
        }

        var uid = new UniqueId(call.Uid);
        var item = (await CurrentAsync(folder, [uid], token).ConfigureAwait(false)).Single();
        if (call.Name == "delete_message")
        {
            bool expunged = await DeleteAsync(client, folder, uid, token).ConfigureAwait(false);
            return new { deleted = true, expunged, folder = folder.FullName, uid = call["uid"] };
        }

        var target = await EnsureFolderAsync(client, call["target_folder"], token).ConfigureAwait(false);
        bool removed = await MoveAsync(client, folder, target, item, token).ConfigureAwait(false);
        return new { moved = true, source_removed = removed, folder = folder.FullName, target_folder = target.FullName,
            uid = call["uid"] };
    }

    private async Task<bool> MoveAsync(ImapClient client, IMailFolder source, IMailFolder target,
        IMessageSummary item, CancellationToken token)
    {
        if (source.FullName == target.FullName || !source.IsOpen || source.Access != FolderAccess.ReadWrite)
            throw new MailboxException("Choose a different destination folder and a writable source.");
        var uid = item.UniqueId;
        if (_provider.SupportsCopy && client.Capabilities.Contains("MOVE"))
        {
            await source.MoveToAsync(uid, target, token).ConfigureAwait(false);
            return true;
        }

        if (_provider.SupportsCopy)
            await source.CopyToAsync(uid, target, token).ConfigureAwait(false);
        else
        {
            using var message = await ReadMessageAsync(source, uid.Id, token).ConfigureAwait(false);
            var flags = (item.Flags ?? MessageFlags.None) &
                (MessageFlags.Seen | MessageFlags.Flagged | MessageFlags.Answered | MessageFlags.Draft);
            await target.AppendAsync(message, flags, item.InternalDate ?? message.Date, token).ConfigureAwait(false);
        }

        // Delete only after the server acknowledges that the destination received the message.
        return await DeleteAsync(client, source, uid, token).ConfigureAwait(false);
    }

    private static async Task<bool> DeleteAsync(ImapClient client, IMailFolder folder, UniqueId uid, CancellationToken token)
    {
        await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, token).ConfigureAwait(false);
        // Never issue an unqualified EXPUNGE. Other clients can have pending deletions in the same folder.
        if (!client.Capabilities.Contains("UIDPLUS"))
            return false;
        try
        {
            await folder.ExpungeAsync([uid], token).ConfigureAwait(false);
            return true;
        }
        catch (ImapCommandException)
        {
            return false;
        }
    }
}
