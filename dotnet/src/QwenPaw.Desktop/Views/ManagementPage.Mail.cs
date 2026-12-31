using Avalonia.Controls;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Mailbox()
    {
        var current = Host.Mail(_agentId);
        var address = Entry(current?.Address, "you@gmail.com");
        var variable = Entry(current?.CredentialVariable ?? "PAW_MAIL_PASSWORD");
        var tools = Toggle("Allow this agent to request mailbox tools", current?.EnableTools == true);
        var review = Toggle("Review new senders before delivery", current?.ReviewSenders != false);
        var actions = Row(ActionButton("Save mailbox", async () =>
        {
            Host.SaveMail(_agentId, new(Value(address), Value(variable), tools.IsChecked == true,
                review.IsChecked == true));
            await ReloadAsync("Mailbox saved. Use Check inbox to start receiving new messages.");
        }, "primary"));
        if (current != null) actions.Children.Add(ActionButton("Disconnect", async () =>
        {
            Host.SaveMail(_agentId, null);
            await ReloadAsync("Mailbox disconnected. Local sender decisions are preserved.");
        }, "flat"));
        Add(Card(Text("Personal mailbox", "section"),
            Text("Connect Gmail, QQ, Foxmail, NetEase, Sina or Aliyun. Keep the app password in an environment variable."),
            Columns(Field("Email address", address), Field("Credential variable name", variable)),
            tools, Text("Each tool call needs approval, including reads. The model can see the results of approved calls."),
            review, actions));
        if (current == null) return;

        var session = Host.OpenMailbox(_agentId);
        var access = session.Access;
        var check = ActionButton("Check inbox", async () =>
        {
            var count = await session.PollAsync(Token);
            await ReloadAsync($"{count} delivered · {access.Pending.Count} waiting for review.");
        });
        Add(Card(Pair(Text(current.Address, "section"), check),
            Text("The first check records a starting point. Later checks bring new previews into Inbox and leave read flags unchanged.")));
        var pending = access.Pending;
        if (pending.Count != 0)
        {
            Add(Text("Sender review", "section"), ListItems(pending, sender =>
            {
                var message = sender.Messages[0];
                var scope = message.Verified ? "Verified sender" : "Unverified sender · this delivery only";
                return Card(Text(message.Sender, "label"), Text(scope),
                    Selectable(message.Subject), Selectable(message.Preview),
                    Row(ActionButton(message.Verified ? "Allow sender" : "Accept message", async () =>
                    {
                        access.Approve(sender.Address);
                        session.DeliverApproved();
                        await ReloadAsync("Accepted previews are in Inbox.");
                    }, "primary"), ActionButton("Dismiss", async () =>
                    {
                        access.Dismiss(sender.Address);
                        await ReloadAsync();
                    }), ActionButton("Block", async () =>
                    {
                        access.Block(sender.Address);
                        await ReloadAsync();
                    }, "danger")));
            }, "No senders waiting for review."));
        }

        var rule = Entry(hint: "name@example.org or *@example.org");
        async Task SaveRuleAsync(bool allow)
        {
            access.SetRule(Value(rule), allow);
            session.DeliverApproved();
            await ReloadAsync("Sender rule saved.");
        }
        Add(Card(Text("Sender rules", "section"),
            Text("An exact address takes precedence over a domain. Unverified messages stay separate."),
            Pair(rule, Row(ActionButton("Allow", () => SaveRuleAsync(true)),
                ActionButton("Block", () => SaveRuleAsync(false), "danger")))));
        Add(ListItems(access.Rules, item => Card(Pair(Stack(Text(item.Address, "label"),
            Text(item.Allow ? "Allowed" : "Blocked")), ActionButton("Remove", async () =>
        {
            access.RemoveRule(item.Address);
            await ReloadAsync();
        }, "flat"))), "No sender rules."));
    }
}
