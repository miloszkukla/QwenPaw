using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task MailboxAsync(string[] args)
    {
        var id = Agent.Id;
        var account = host.Mail(id);
        switch (args)
        {
            case ["configure", var address, var variable]:
                host.SaveMail(id, new MailAccount(address, variable));
                return;
            case ["off"]:
                host.SaveMail(id, null);
                return;
            case ["show"] when account is null:
                Json(new { configured = false });
                return;
            case ["tools", var enabled] when account != null:
                host.SaveMail(id, account with { EnableTools = On(enabled) });
                return;
        }
        var mail = host.OpenMailbox(id);
        var access = mail.Access;
        switch (args)
        {
            case ["watch"]:
                await foreach (var item in mail.WatchAsync(token)) Json(item);
                return;
            case ["poll"]:
                Json(new { delivered = await mail.PollAsync(token), pending = access.Pending.Count });
                return;
            case ["show"]:
                Json(new { account, access.Pending, access.Rules, queued = access.Approved.Count });
                return;
            case ["allow" or "deny", var rule]: access.SetRule(rule, args[0] == "allow"); break;
            case ["remove", var rule]: access.RemoveRule(rule); break;
            case ["approve", var sender]: access.Approve(sender); break;
            case ["block", var sender]: access.Block(sender); break;
            case ["dismiss", var sender]: access.Dismiss(sender); break;
            default: throw new ArgumentException("Choose a mailbox operation. Use mailbox show to review senders.");
        }
        Json(new { delivered = mail.DeliverApproved(), pending = access.Pending.Count, access.Rules });
    }
}
