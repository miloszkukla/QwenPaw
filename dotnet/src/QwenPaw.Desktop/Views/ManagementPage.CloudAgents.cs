using System.Globalization;
using Avalonia.Controls;
using QwenPaw.CloudAgents;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void CloudAgents()
    {
        var settings = Host.CloudRegistry(_agentId);
        Add(Text("Cloud agents", "section"),
            Text("Save trusted A2A destinations for this agent. Connect only the ones you want to use in the selected chat. " +
                "Each discovery or remote message needs approval. Sending a message may incur charges or change resources."));
        if (_shell.Chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false } chat && chat.AgentId == _agentId)
        {
            var active = Host.ConnectedCloud(chat.Id);
            if (active.Count > 0)
                Add(Card(Text($"Connected in {chat.Name}", "label"),
                    Selectable(string.Join("\n", active.Select(a => a.Alias + " · " + a.Url))),
                    Row(ActionButton("Disconnect cloud agents", async () =>
                    {
                        await Host.DisconnectCloudAsync(chat.Id);
                        await ReloadAsync("Local connections closed. Requests already received by an agent may still run.");
                    }))));
            else if (settings.Agents.Count > 0)
                Add(Card(Text($"Chat · {chat.Name}", "label"),
                    Row(ActionButton("Connect cloud agents", () => TrustCloudAsync(chat, settings), "primary"))));
        }
        else Add(Text("Select an active local chat to connect a cloud agent."));
        Add(Row(ActionButton("Add destination", () => EditCloudAgentAsync(settings)),
            ActionButton("Browse Skills Hub", () => BrowseCloudAgentsAsync(settings))));
        Add(ListItems(settings.Agents, agent =>
            Card(Text(agent.Alias, "label"), CloudDestination(agent),
                Row(ActionButton("Read public card", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Read public card",
                        $"Connect without credentials to {agent.Url}/.well-known/agent-card.json?", "Read card")) return;
                    using var client = new CloudAgentClient(_agentId, [agent]);
                    var info = await client.DiscoverAsync(agent.Alias, Token);
                    if (Token.IsCancellationRequested) return;
                    await WindowActions.DialogAsync(Owner, "Public agent card", Stack(Text("Unverified remote description"),
                        Selectable(CloudDescription(info))), "Close", token: Token);
                }), ActionButton("Edit", () => EditCloudAgentAsync(settings, agent)), ActionButton("Remove", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Remove destination", $"Remove {agent.Alias}? " +
                        "This disconnects this agent’s active cloud sessions.", "Remove")) return;
                    Host.SaveCloudAgents(_agentId, settings.Revision, settings.Agents.Where(a => a.Alias != agent.Alias).ToArray());
                    await ReloadAsync("Cloud destination removed.");
                }))), "No cloud destinations saved."));
    }

    private static Control CloudDestination(CloudAgent agent) =>
        Selectable($"{agent.RpcUrl}\n{agent.Auth}" + (agent.KeyVariable == null ? "" : $" · {agent.KeyVariable}") +
            $" · {agent.TimeoutSeconds}s · " + (agent.Streaming ? "Streaming" : "Single response"));

    private static string CloudDescription(CloudAgentInfo info) =>
        $"{info.Name}\n{info.Url}\n{info.Description}\n\n" +
        string.Join("\n\n", info.Skills.Select(s => $"{s.Name}\n{s.Description}"));

    private async Task TrustCloudAsync(ChatSpec chat, CloudSettings settings)
    {
        var choices = settings.Agents.Select(a => (Agent: a, Check: Toggle(a.Alias, false))).ToArray();
        var body = Stack(Text($"Offer the checked destinations in {chat.Name} until you disconnect or exit. " +
            "This replaces any cloud connection for this chat in another process. " +
            "The model can see the aliases and request a remote action. Review each message before sending."));
        foreach (var item in choices) body.Children.Add(Card(item.Check, CloudDestination(item.Agent)));
        if (!await WindowActions.DialogAsync(Owner, "Review destinations", body, "Connect", validate: () =>
        {
            if (_shell.Chat?.Id != chat.Id) throw new InvalidOperationException("The selected chat changed.");
            Host.ConnectCloud(chat.Id, settings.Revision, choices.Where(i => i.Check.IsChecked == true)
                .Select(i => i.Agent.Alias).ToArray());
        }, token: Token)) return;
        await ReloadAsync("Selected destinations available for this chat with tools enabled.");
    }

    private async Task EditCloudAgentAsync(CloudSettings settings, CloudAgent? prior = null, CloudAgentInfo? candidate = null)
    {
        var alias = Entry(prior?.Alias ?? candidate?.Alias, "inventory");
        var url = Entry(prior?.Url ?? candidate?.Url, "https://");
        var auth = Select(Enum.GetNames<CloudAuth>(), (prior?.Auth ?? candidate?.Auth ?? CloudAuth.None).ToString());
        var variable = Entry(prior?.KeyVariable, "PAW_AGENT_BEARER");
        var timeout = Entry((prior?.TimeoutSeconds ?? 60).ToString(CultureInfo.InvariantCulture));
        var stream = Toggle("Stream replies", prior?.Streaming ?? true);
        var form = Stack(Text("Use a trusted public HTTPS endpoint. Save only a dedicated variable name. " +
            "Gateway uses a pre-issued bearer for an Alibaba Cloud endpoint. Never enter a token or access key here."),
            Field("Alias", alias), Field("Destination URL", url), Columns(Field("Authentication", auth),
                Field("Timeout (seconds)", timeout)), Field("Credential variable", variable), stream,
            Text("Saving changes disconnects active cloud sessions for this agent."));
        void Update()
        {
            variable.IsEnabled = auth.SelectedItem?.ToString() != nameof(CloudAuth.None);
            if (!variable.IsEnabled) variable.Text = "";
        }
        auth.SelectionChanged += (_, _) => Update();
        Update();
        if (!await WindowActions.DialogAsync(Owner, "Cloud destination", form, "Save destination", validate: () =>
        {
            var item = new CloudAgent(Value(alias), Value(url), Enum.Parse<CloudAuth>((string)auth.SelectedItem!),
                Optional(variable), int.Parse(Value(timeout), CultureInfo.InvariantCulture), stream.IsChecked == true);
            Host.SaveCloudAgents(_agentId, settings.Revision, [.. settings.Agents.Where(a => a != prior), item]);
        }, token: Token)) return;
        await ReloadAsync("Destination saved. Connect it separately to use in chat.");
    }

    private async Task BrowseCloudAgentsAsync(CloudSettings settings)
    {
        if (!await _shell.Actions.ConfirmAsync("Browse Skills Hub",
            "Fetch the public catalogue from agenthub.cn-beijing.aliyuncs.com? No saved credentials or messages are sent.",
            "Fetch catalogue")) return;
        using var client = new CloudAgentClient(_agentId, settings.Agents);
        var results = await client.BrowseHubAsync(Token);
        if (Token.IsCancellationRequested) return;
        if (results.Count == 0) { _shell.Report("No compatible cloud agents found."); return; }
        var picker = Select(results.Select(a => a.Alias), results[0].Alias);
        var details = Selectable(CloudDescription(results[0]));
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex >= 0) details.Text = CloudDescription(results[picker.SelectedIndex]);
        };
        var body = Stack(Text("These descriptions come from an external catalogue. Verify the destination yourself."),
            Field("Candidate", picker), details);
        if (await WindowActions.DialogAsync(Owner, "Skills Hub", body, "Review registration", token: Token)
            && picker.SelectedIndex >= 0) await EditCloudAgentAsync(settings, candidate: results[picker.SelectedIndex]);
    }
}
