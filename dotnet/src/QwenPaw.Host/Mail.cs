using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Mailbox;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed record MailAccount(string Address, string CredentialVariable, bool EnableTools = false,
    bool ReviewSenders = true);

public sealed partial class PawHost
{
    public MailAccount? Mail(string agentId) =>
        JsonSerializer.Deserialize<MailAccount>(Store.Setting("mail:" + agentId) ?? "null", Json);

    public void SaveMail(string agentId, MailAccount? account)
    {
        if (account != null) _ = CreateMailbox(agentId, account);
        Store.SetSetting("mail:" + Agent(agentId).Id, account == null ? null : JsonSerializer.Serialize(account, Json));
    }

    private MailboxService CreateMailbox(string agentId, MailAccount account) =>
        new(new(account.Address, account.CredentialVariable, AgentData(agentId, "mailbox"), account.ReviewSenders),
            Workspace(agentId));

    public MailSession OpenMailbox(string agentId)
    {
        var account = Mail(agentId) ?? throw new InvalidOperationException("Configure a personal mailbox first.");
        return new(this, agentId, account, CreateMailbox(agentId, account));
    }

    private IEnumerable<ToolBinding> MailTools(ChatSpec chat)
    {
        if (chat.Channel != "console" || Mail(chat.AgentId) is not { EnableTools: true } account) return [];
        return CreateMailbox(chat.AgentId, account).Tools.Select(tool => tool with
        {
            Execute = (call, token) =>
            {
                if (Mail(chat.AgentId) != account) throw new InvalidOperationException("Mailbox access has changed.");
                return tool.Execute(call, token);
            }
        });
    }
}

public sealed class MailSession
{
    private readonly PawHost _host;
    private readonly string _agentId;
    private readonly MailAccount _account;
    private readonly MailboxService _mailbox;

    internal MailSession(PawHost host, string agentId, MailAccount account, MailboxService mailbox)
    {
        _host = host;
        _agentId = agentId;
        _account = account;
        _mailbox = mailbox;
    }

    public MailAccessControl Access => _mailbox.Access;

    private void CheckAccount()
    {
        if (_host.Mail(_agentId) != _account) throw new InvalidOperationException("Mailbox settings have changed.");
    }

    public async Task<int> PollAsync(CancellationToken token)
    {
        CheckAccount();
        await _mailbox.PollAsync(token).ConfigureAwait(false);
        return DeliverApproved();
    }

    public int DeliverApproved()
    {
        CheckAccount();
        var notices = Access.Approved;
        foreach (var notice in notices) Deliver(notice);
        return notices.Count;
    }

    private InboxMessage Deliver(MailNotice notice)
    {
        CheckAccount();
        var key = $"{_account.Address.ToLowerInvariant()}:{notice.UidValidity}:{notice.Uid}";
        var payload = JsonSerializer.SerializeToElement(new
        {
            notice.Sender, notice.Verified, notice.ReceivedAt, notice.Uid, notice.UidValidity
        }, PawHost.Json);
        var prefix = notice.Verified ? "" : "(Unverified sender) ";
        var item = _host.Inbox.PublishOnce(new(_agentId, "mail", key, "mail_received", "success",
            $"{prefix}{notice.Sender} · {notice.Subject}", notice.Preview, Payload: payload));
        Access.Acknowledge(notice.UidValidity, notice.Uid);
        return item;
    }

    public async IAsyncEnumerable<InboxMessage> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        CheckAccount();
        using var connected = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitor = MonitorSettingsAsync(connected);
        try
        {
            await foreach (var notice in _mailbox.WatchAsync(cancellationToken: connected.Token).ConfigureAwait(false))
                yield return Deliver(notice);
        }
        finally
        {
            await connected.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
    }

    private async Task MonitorSettingsAsync(CancellationTokenSource connected)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(connected.Token).ConfigureAwait(false)) CheckAccount();
        }
        catch (OperationCanceledException) when (connected.IsCancellationRequested) { }
        finally { await connected.CancelAsync().ConfigureAwait(false); }
    }
}
