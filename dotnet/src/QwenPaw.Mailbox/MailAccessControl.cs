using MimeKit;

namespace QwenPaw.Mailbox;

public enum MailSenderStatus { Unknown, Pending, Allowed, Blocked }

public sealed record MailNotice(uint UidValidity, uint Uid, string Sender, string Subject, DateTimeOffset ReceivedAt,
    bool Verified, string Preview = "", string DisplayName = "")
{
    public string Key => Verified ? Sender.Trim().ToLowerInvariant() : $"unverified-{UidValidity}-{Uid}@invalid.local";
}

public sealed record MailRule(string Address, bool Allow, string DisplayName = "", string Remark = "");
public sealed record PendingSender(string Address, string DisplayName, string Remark, IReadOnlyList<MailNotice> Messages);

internal sealed class AccessState
{
    public uint? UidValidity { get; set; }
    public uint LastUid { get; set; }
    public Dictionary<string, MailRule> Rules { get; init; } = [];
    public Dictionary<string, PendingSender> Pending { get; init; } = [];
    public List<MailNotice> Approved { get; init; } = [];
}

/// <summary>Host-only management for the automatic inbox feed. Agents cannot edit access rules.</summary>
public sealed class MailAccessControl
{
    private readonly StateFile<AccessState> _state;

    internal MailAccessControl(string directory) => _state = new(directory, "access");

    public IReadOnlyList<MailRule> Rules => _state.Read().Rules.Values.OrderBy(r => r.Address).ToArray();
    public IReadOnlyList<PendingSender> Pending => _state.Read().Pending.Values.ToArray();
    public IReadOnlyList<MailNotice> Approved => _state.Read().Approved;
    public MailSenderStatus Check(string address) => Check(_state.Read(), Normalize(address, pending: true));

    public void SetRule(string address, bool allow, string displayName = "", string remark = "")
    {
        var key = Normalize(address);
        ValidateNote(displayName, remark);
        _state.Update(state =>
        {
            state.Rules[key] = new(key, allow, displayName, remark);
            foreach (var sender in state.Pending.Keys.ToArray())
            {
                var status = Check(state, sender);
                if (status is MailSenderStatus.Allowed or MailSenderStatus.Blocked)
                    Resolve(state, sender, status == MailSenderStatus.Allowed);
            }
            state.Approved.RemoveAll(m => m.Verified && Check(state, m.Key) == MailSenderStatus.Blocked);
        });
    }

    public void RemoveRule(string address) => _state.Update(state => state.Rules.Remove(Normalize(address)));

    public void Annotate(string address, string remark)
    {
        ValidateNote("", remark);
        string key = Normalize(address, pending: true);
        _state.Update(state =>
        {
            if (state.Pending.TryGetValue(key, out var item))
                state.Pending[key] = item with { Remark = remark };
            else if (state.Rules.TryGetValue(key, out var rule))
                state.Rules[key] = rule with { Remark = remark };
            else
                throw new MailboxException("The selected sender is no longer present.");
        });
    }

    public void Approve(string address) => Decide(address, true);
    public void Block(string address) => Decide(address, false);
    public void Dismiss(string address) => _state.Update(state => state.Pending.Remove(Normalize(address, pending: true)));

    /// <summary>Acknowledge only after the receiving host durably accepts the event.</summary>
    public void Acknowledge(uint uidValidity, uint uid) =>
        _state.Update(state => state.Approved.RemoveAll(m => m.UidValidity == uidValidity && m.Uid == uid));

    private void Decide(string address, bool allow)
    {
        string key = Normalize(address, pending: true);
        _state.Update(state =>
        {
            if (!state.Pending.TryGetValue(key, out var pending))
                throw new MailboxException("The selected sender is no longer pending.");
            // A header-only identity is a decision about a single delivery, never a sender rule.
            if (pending.Messages.All(m => m.Verified))
                state.Rules[key] = new(key, allow, pending.DisplayName, pending.Remark);
            Resolve(state, key, allow);
        });
    }

    private static void Resolve(AccessState state, string key, bool allow)
    {
        if (state.Pending.Remove(key, out var item) && allow)
            foreach (var message in item.Messages)
                Enqueue(state, message);
    }

    private static void Enqueue(AccessState state, MailNotice message)
    {
        if (state.Approved.Any(m => m.UidValidity == message.UidValidity && m.Uid == message.Uid))
            return;
        if (state.Approved.Count >= 1000)
            throw new MailboxException("Acknowledge earlier deliveries before fetching more messages.");
        state.Approved.Add(message);
    }

    internal (uint? Validity, uint LastUid) Cursor()
    {
        var state = _state.Read();
        return (state.UidValidity, state.LastUid);
    }

    internal void Reset(uint validity, uint latest, uint? previous)
    {
        _state.Update(state =>
        {
            if (state.UidValidity != previous)
                return;
            state.UidValidity = validity;
            state.LastUid = latest;
            state.Pending.Clear();
            state.Approved.Clear();
        });
    }

    internal void Receive(IReadOnlyList<MailNotice> incoming, bool accessControlEnabled)
    {
        _state.Update(state =>
        {
            foreach (var message in incoming.OrderBy(m => m.Uid))
            {
                if (state.UidValidity != message.UidValidity || state.LastUid >= message.Uid)
                    continue;
                state.LastUid = message.Uid;
                var key = message.Key;
                var status = !accessControlEnabled ? MailSenderStatus.Allowed
                    : message.Verified ? Check(state, key) : MailSenderStatus.Unknown;
                if (status == MailSenderStatus.Blocked)
                    continue;
                if (status == MailSenderStatus.Allowed)
                {
                    Enqueue(state, message);
                    continue;
                }
                if (state.Pending.TryGetValue(key, out var pending))
                {
                    if (pending.Messages.Count >= 100)
                        throw new MailboxException("Review this sender before accepting more pending messages.");
                    state.Pending[key] = pending with { Messages = [..pending.Messages, message] };
                    continue;
                }
                if (state.Pending.Count >= 500)
                    state.Pending.Remove(state.Pending.MinBy(p => p.Value.Messages[0].ReceivedAt).Key);
                state.Pending[key] = new(key, message.DisplayName, "", [message]);
            }
        });
    }

    private static MailSenderStatus Check(AccessState state, string address)
    {
        if (state.Rules.TryGetValue(address, out var rule) ||
            !address.EndsWith("@invalid.local", StringComparison.Ordinal) &&
            state.Rules.TryGetValue("*" + address[address.IndexOf('@')..], out rule))
            return rule.Allow ? MailSenderStatus.Allowed : MailSenderStatus.Blocked;
        return state.Pending.ContainsKey(address) ? MailSenderStatus.Pending : MailSenderStatus.Unknown;
    }

    private static string Normalize(string address, bool pending = false)
    {
        string key = address.Trim().ToLowerInvariant();
        string candidate = key.StartsWith("*@", StringComparison.Ordinal) ? "wildcard" + key[1..] : key;
        if (candidate.Contains('*') || !MailboxAddress.TryParse(candidate, out var mailbox) ||
            mailbox.Address != candidate || candidate.Count(c => c == '@') != 1 || candidate.Length > 254 ||
            candidate.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !mailbox.Domain.Contains('.') ||
            Uri.CheckHostName(mailbox.Domain) != UriHostNameType.Dns || !pending && mailbox.Domain == "invalid.local")
            throw new ArgumentException("Choose a mailbox address or an exact domain wildcard.");
        return key;
    }

    private static void ValidateNote(string displayName, string remark)
    {
        if (displayName.Length > 256 || remark.Length > 1024)
            throw new ArgumentException("The sender name or note is too long.");
    }
}
