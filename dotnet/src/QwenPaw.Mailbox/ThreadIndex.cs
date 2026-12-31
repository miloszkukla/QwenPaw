using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Mailbox;

internal sealed record FolderCache(uint UidValidity, MailEnvelope[] Messages, bool Truncated);

internal sealed class ThreadIndex
{
    internal static readonly string[] SystemLabels = ["inbox", "sent", "spam", "trash"];
    public Dictionary<string, FolderCache> Folders { get; set; } = [];
    public Dictionary<string, string[]> Labels { get; init; } = [];

    internal Conversation[] Conversations()
    {
        var groups = new Dictionary<string, List<MailEnvelope>>();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var subjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Folders.Values.SelectMany(f => f.Messages).OrderBy(m => m.Date))
        {
            string[] references = item.References.Append(item.InReplyTo).Append(item.MessageId)
                .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string subject = Regex.Replace(item.Subject, @"^\s*(?:(?:re|fw|fwd|回复|转发)\s*[:：]\s*)+",
                "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking).Trim();
            string key = subject + "\n" + string.Join('\n', Participants([item]));
            string? group = references.Select(id => ids.GetValueOrDefault(id)).FirstOrDefault(id => id != null);
            if (group == null && subject.Length != 0 && item.References.Length == 0 && string.IsNullOrEmpty(item.InReplyTo))
                subjects.TryGetValue(key, out group);
            string anchor = references.FirstOrDefault() ??
                (subject.Length == 0 ? item.Folder + "/" + item.UidValidity + "/" + item.Uid : key);
            group ??= Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(anchor)))[..24];
            if (!groups.TryGetValue(group, out var messages))
                groups[group] = messages = [];
            messages.Add(item);
            subjects.TryAdd(key, group);
            foreach (var id in references)
                ids.TryAdd(id, group);
        }
        return groups.Select(pair =>
        {
            var messages = pair.Value.ToArray();
            string[] system = messages.Select(m => IsInbox(m) ? "inbox" : "sent").Distinct().ToArray();
            string[] labels = system.Concat(Labels.GetValueOrDefault(pair.Key) ?? []).Order().ToArray();
            return new Conversation(pair.Key, messages, labels, Participants(messages));
        }).OrderByDescending(t => t.Latest).ToArray();
    }

    private static string[] Participants(MailEnvelope[] messages) =>
        messages.SelectMany(m => m.To.Append(m.From).Concat(m.Cc)).Where(s => s.Length > 0)
            .Select(s => s.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();

    internal static bool IsInbox(MailEnvelope item) => item.Folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase);

    internal object Statistics(int days, Conversation[] conversations)
    {
        var messages = Folders.Values.SelectMany(folder => folder.Messages).ToArray();
        var inbox = messages.Where(IsInbox).ToArray();
        var sent = messages.Where(m => !IsInbox(m)).ToArray();
        var received = inbox.Where(m => m.MessageId != null).GroupBy(m => m.MessageId!)
            .ToDictionary(g => g.Key, g => g.First().Date, StringComparer.Ordinal);
        var times = sent.Where(m => m.InReplyTo != null && received.ContainsKey(m.InReplyTo))
            .Select(m => (m.Date - received[m.InReplyTo!]).TotalHours).Where(t => t >= 0).Order().ToArray();
        return new
        {
            days, truncated = Folders.Values.Any(f => f.Truncated),
            total_received = inbox.Length, total_sent = sent.Length, unread = inbox.Count(m => !m.Read),
            flagged = inbox.Count(m => m.Flagged), messages_with_attachments = messages.Count(m => m.HasAttachments),
            pending_reply_count = conversations.Count(t => IsInbox(t.Messages[^1])),
            top_senders = Top(inbox.Select(m => m.From)), top_recipients = Top(sent.SelectMany(m => m.To)),
            daily = messages.GroupBy(m => DateOnly.FromDateTime(m.Date.UtcDateTime)).OrderBy(g => g.Key)
                .Select(g => new { day = g.Key, received = g.Count(IsInbox), sent = g.Count(m => !IsInbox(m)) }),
            mean_response_hours = times.Length == 0 ? (double?)null : times.Average(),
            median_response_hours = times.Length == 0 ? (double?)null : (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2,
            largest_messages = messages.OrderByDescending(m => m.Size).Take(5)
                .Select(m => new { m.Folder, m.Uid, m.Subject, m.Size })
        };

        static object Top(IEnumerable<string> addresses) => addresses.Where(a => a.Length != 0)
            .GroupBy(a => a, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(10)
            .Select(g => new { address = g.Key, count = g.Count() });
    }

    internal void UpdateLabels(string id, string[] add, string[] remove)
    {
        if (add.Length + remove.Length == 0 || add.Concat(remove).Any(label => label.Length is 0 or > 64 ||
            SystemLabels.Contains(label, StringComparer.OrdinalIgnoreCase)))
            throw new MailboxException("Choose custom thread labels up to 64 characters. System labels are read-only.");
        var labels = new HashSet<string>(Labels.GetValueOrDefault(id) ?? [], StringComparer.OrdinalIgnoreCase);
        labels.UnionWith(add);
        labels.ExceptWith(remove);
        if (labels.Count > 64)
            throw new MailboxException("A thread can have up to 64 custom labels.");
        if (labels.Count == 0)
            Labels.Remove(id);
        else
            Labels[id] = labels.Order().ToArray();
    }
}

internal sealed record Conversation(string Id, MailEnvelope[] Messages, string[] Labels, string[] Participants)
{
    internal DateTimeOffset Latest => Messages[^1].Date;

    internal object Summary() => new
    {
        thread_id = Id, subject = Messages[0].Subject, participants = Participants,
        message_count = Messages.Length, latest_date = Latest, latest_timestamp = Latest.ToUnixTimeSeconds(),
        labels = Labels, unread_count = Messages.Count(m => !m.Read)
    };

    internal bool Matches(MailCall call) =>
        call.Many("labels").All(label => Labels.Contains(label, StringComparer.OrdinalIgnoreCase)) &&
        (call.Get("sender") is not { } sender || Messages.Any(m => m.From.Contains(sender, StringComparison.OrdinalIgnoreCase))) &&
        (call.Get("recipient") is not { } recipient || Messages.Any(m => m.To.Any(t =>
            t.Contains(recipient, StringComparison.OrdinalIgnoreCase)))) &&
        (call.Get("subject") is not { } subject || Messages[0].Subject.Contains(subject, StringComparison.OrdinalIgnoreCase)) &&
        (call.Date("before") is not { } before || Latest.UtcDateTime < before) &&
        (call.Date("after") is not { } after || Latest.UtcDateTime >= after);
}
