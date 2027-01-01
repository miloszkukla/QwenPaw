using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Speech;
using QwenPaw.Web;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private static string[] Values(TextBox box) =>
        Value(box).Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToArray();

    private void Connections()
    {
        Add(Text("Connections for " + Agent.Name, "title"));
        switch (Tabs("MCP servers", "Web tools", "Browser", "Chrome", "Channels", "Mailbox", "Plugins", "Mobile", "ACP", "Computer", "Cloud agents", "Team Hub"))
        {
            case "Web tools": WebSettings(); break;
            case "Browser": BrowserSettings(); break;
            case "Chrome": ChromeSettings(); break;
            case "Channels": Channels(); break;
            case "Mailbox": Mailbox(); break;
            case "Plugins": Plugins(); break;
            case "Mobile": Mobile(); break;
            case "ACP": AcpRunners(); break;
            case "Computer": ComputerSettings(); break;
            case "Cloud agents": CloudAgents(); break;
            case "Team Hub": TeamHub(); break;
            default: McpServers(); break;
        }
    }

    private void TeamHub()
    {
        Add(Card(Text("Join a local team", "section"),
            Text("Sign in to a trusted Hub on this computer, or use an invitation to join. Ask your operator for the port number."),
            Text("Team chats, usage and runtime controls open in a separate window. Closing it clears your session here. Your desktop profile stays separate.", "muted"),
            ActionButton("Open Team Hub", () => new HubClient.HubWindow().ShowDialog(Owner), "primary")));
    }

    private void WebSettings()
    {
        var current = Host.WebOptions(_agentId);
        var search = Toggle("Enable web search", current.SearchEnabled);
        var fetch = Toggle("Enable reading public web pages", current.FetchEnabled);
        var provider = Select(Enum.GetNames<SearchProvider>(), current.Provider.ToString());
        var usePrivate = Toggle("Use this agent’s private search key", current.PrivateSearchKey);
        var key = Text("");
        void ShowKey()
        {
            var name = PawHost.SearchKeyName(Enum.Parse<SearchProvider>((string)provider.SelectedItem!));
            key.Text = usePrivate.IsChecked == true
                ? $"Set {name} in Workspace → Variables. Shell access is unnecessary."
                : $"Set {name} in the app environment. " +
                (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)) ? "No key detected." : "Key detected.");
        }
        provider.SelectionChanged += (_, _) =>
        {
            usePrivate.IsChecked = false;
            ShowKey();
        };
        usePrivate.IsCheckedChanged += (_, _) => ShowKey();
        ShowKey();
        Add(Card(Text("Web access", "section"), Text("Each search or page request needs approval."),
            search, Field("Search provider", provider), usePrivate, key, fetch, ActionButton("Save web settings", async () =>
            {
                Host.SaveWebOptions(_agentId, new(search.IsChecked == true, fetch.IsChecked == true,
                    Enum.Parse<SearchProvider>((string)provider.SelectedItem!), usePrivate.IsChecked == true));
                await ReloadAsync("Web settings saved.");
            }, "primary")));
    }

    private void McpServers()
    {
        Add(Pair(Text("Connect a trusted tool server for this session. Each tool call needs approval."),
            ActionButton("Add server", () => EditConnectorAsync(null), "primary")));
        Add(ListItems(Host.Connectors(_agentId), spec =>
        {
            var connected = Host.IsConnected(_agentId, spec.Name);
            var actions = Row(ActionButton(connected ? "Disconnect" : "Connect", async () =>
            {
                if (connected)
                {
                    await Host.DisconnectAsync(_agentId, spec.Name);
                    await ReloadAsync("Disconnected.");
                    return;
                }
                var form = Stack(Text(Path.IsPathFullyQualified(spec.Endpoint)
                    ? "This will run a program on your computer. Only start software you trust."
                    : "This will connect to an external tool server."), Selectable(spec.Endpoint, true));
                if (spec.Arguments?.Length > 0) form.Children.Add(Selectable(string.Join("\n", spec.Arguments), true));
                if (spec.TokenVariable != null) form.Children.Add(Text("Bearer token from " + spec.TokenVariable));
                if (Host.Accounts.Selected(_agentId, spec.Name, true) != null)
                    form.Children.Add(Text("Using this agent’s OAuth login."));
                form.Children.Add(Text("Tools · " + (spec.AllowedTools == null ? "All advertised" : string.Join(", ", spec.AllowedTools))));
                if (!await WindowActions.DialogAsync(Owner, "Trust " + spec.Name + " this session?", form, "Connect")) return;
                var tools = await Host.ConnectAsync(_agentId, spec, Token);
                await ReloadAsync($"Connected to {spec.Name} · {tools.Count} tools.");
            }, connected ? "active" : null));
            if (connected)
            {
                var reader = Host.Catalog(_agentId, spec.Name);
                if (reader.SupportsResources)
                    actions.Children.Add(ActionButton("Resources", () => ShowResourcesAsync(spec.Name, reader)));
                if (reader.SupportsPrompts)
                    actions.Children.Add(ActionButton("Prompts", () => ShowPromptsAsync(spec.Name, reader)));
            }
            if (!connected) actions.Children.Add(ActionButton("Edit", () => EditConnectorAsync(spec)));
            if (!connected && !Path.IsPathFullyQualified(spec.Endpoint) && spec.TokenVariable == null)
                AddLoginActions(actions, spec.Name, spec);
            actions.Children.Add(ActionButton("Remove", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Remove server?", spec.Name, "Remove")) return;
                await Host.RemoveConnectorAsync(_agentId, spec.Name);
                await ReloadAsync();
            }, "danger"));
            return Card(Pair(Text(spec.Name, "section"), Text(connected ? "Connected" : "Disconnected")),
                Selectable(spec.Endpoint), actions);
        }, "No servers configured."));
    }

    private async Task EditConnectorAsync(Connector? spec)
    {
        var name = Entry(spec?.Name, "my-server");
        name.IsReadOnly = spec != null;
        var endpoint = Entry(spec?.Endpoint, "https://example.org/mcp");
        var args = Entry(string.Join("\n", spec?.Arguments ?? []), lines: 3);
        var key = Entry(spec?.TokenVariable, "MCP_TOKEN");
        var tools = Entry(string.Join(", ", spec?.AllowedTools ?? []), "All advertised tools");
        var browse = ActionButton("Browse", async () =>
        {
            if (await PickPathAsync("Choose a trusted executable") is { } path) endpoint.Text = path;
        });
        if (!await WindowActions.DialogAsync(Owner, spec == null ? "Add server" : "Edit server",
            Stack(Field("Name", name), Field("URL or absolute executable path", Pair(endpoint, browse)),
                Field("Program arguments, one per line", args), Field("HTTP token environment variable", key),
                Field("Allowed tool names, comma separated", tools),
                Text("Arguments are stored in this profile. Keep secrets in environment variables.")), "Save")) return;
        var allowed = Values(tools);
        if (spec == null && Host.Connectors(_agentId).Any(c => c.Name == Value(name)))
            throw new InvalidOperationException("A server with this name already exists.");
        Host.SaveConnector(_agentId, new(Value(name), Value(endpoint),
            Value(args).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Optional(key), allowed.Length == 0 ? null : allowed));
        await ReloadAsync("Server saved.");
    }

    private string? _selectedChannel;

    private void Channels()
    {
        if (_showReceipts)
        {
            ReceiptPage();
            return;
        }
        Add(Text("Start a listener to reply automatically to selected conversations. Channel replies have no workspace or tool access."));
        var platforms = ChannelConfig.Platforms;
        var running = platforms.Where(p => Host.ListeningAgent(p.Id) != null).Select(p => p.Title).ToArray();
        _selectedChannel ??= running.FirstOrDefault() ?? platforms[0].Title;
        var picker = Select(platforms.Select(p => p.Title), _selectedChannel);
        picker.SelectionChanged += async (_, _) =>
        {
            if (picker.SelectedItem is not string title || title == _selectedChannel) return;
            _selectedChannel = title;
            await _shell.GuardAsync(LoadAsync);
        };
        Add(Pair(Field("Channel", picker), ActionButton("Delivery receipts", async () =>
        {
            _showReceipts = true;
            _receiptOffset = 0;
            await ReloadAsync();
        })));
        if (running.Length > 0) Add(Text("Listening · " + string.Join(", ", running)));
        foreach (var (name, platform, variables) in platforms.Where(p => p.Title == _selectedChannel))
        {
            var owner = Host.ListeningAgent(name);
            var config = Host.Channel(_agentId, name);
            var senders = Entry(string.Join(", ", config.Senders));
            var conversations = Entry(string.Join(", ", config.Conversations));
            var mention = Toggle("Require a mention in groups", config.RequireMention);
            var follow = Toggle("Follow accepted threads without another mention", config.FollowThreads);
            var lark = Toggle("Connect through Lark", config.UseLark);
            var server = Entry(config.Server, name == "mqtt" ? "mqtts://broker.example.org" : "https://example.org");
            var account = Entry(config.BotId, name == "matrix" ? "@bot:example.org" : "Numeric QQ account ID");
            var label = Entry(config.AccountLabel, "Separate the chat history of each account");
            var subscribe = Entry(config.SubscribeTopic, "devices/+/in");
            var publish = Entry(config.PublishTopic, "devices/{client_id}/out");
            var authenticate = Toggle("Use broker credentials", config.MqttAuth);
            var port = Entry(config.Port.ToString());
            var tenant = Entry(config.TenantId, "Optional tenant ID or domain");
            var database = Entry(config.MessageDatabase, "Absolute path to chat.db");
            var sender = Entry(config.MessageSender, "Absolute path to the imsg binary");
            string[] audio = ["Text messages only", "Whisper and eSpeak NG", "Whisper and FFmpeg Flite"];
            var mode = Select(audio, audio[config.Speech == null ? 0 : config.Speech.Backend == SpeechBackend.EspeakNg ? 1 : 2]);
            var synthesizer = Entry(config.Speech?.Executable, "Absolute path to eSpeak NG or FFmpeg");
            var voice = Entry(config.Speech?.Voice, "Default");
            var form = Stack(Columns(Field("Allowed sender IDs", senders), Field("Conversation IDs", conversations)));
            if (name is "mattermost" or "matrix") form.Children.Add(Field("Server URL", server));
            if (name == "matrix") form.Children.Add(Field("Matrix bot ID", account));
            if (name == "onebot")
                form.Children.Add(Columns(Field("Bot account", account), Field("Loopback WebSocket port", port)));
            if (name == "feishu") form.Children.Add(lark);
            if (name == "wecom") form.Children.Add(Text("WeCom delivers messages addressed to this bot."));
            else if (name == "mqtt")
            {
                form.Children.Add(Field("Broker URI", server));
                form.Children.Add(Columns(Field("Subscribe topic", subscribe), Field("Reply topic", publish)));
                form.Children.Add(authenticate);
                form.Children.Add(Text("Use broker permissions to restrict who can publish to each device topic.", "muted"));
            }
            else if (name == "wechat") form.Children.Add(Text("Replies require a fresh iLink message context."));
            else if (name == "xiaoyi") form.Children.Add(Text("Use the session ID in both allowlists."));
            else if (name == "azure_bot")
            {
                form.Children.Add(Columns(Field("Tenant", tenant), Field("Loopback HTTP port", port)));
                form.Children.Add(mention);
                form.Children.Add(Text("Forward /api/messages from a trusted HTTPS proxy. Use channelId:conversation.id for each conversation."));
            }
            else if (name == "imessage")
            {
                form.Children.Add(Field("Messages database", database));
                form.Children.Add(Field("Trusted imsg executable", sender));
                form.Children.Add(Text("Direct iMessage only. Use a phone number with country code or email, and imessage:<sender> as the conversation."));
            }
            else if (name == "voice")
            {
                form.Children.Add(Columns(Field("Public HTTPS proxy URL", server), Field("Loopback HTTP port", port)));
                form.Children.Add(Text("Use the caller and called numbers as sender and conversation. Twilio handles transcription and speech."));
            }
            else if (name == "sip")
            {
                form.Children.Add(Field("Loopback TCP port", port));
                form.Children.Add(Text("Use the full SIP From and To URIs. The gateway must authenticate every connection."));
                form.Children.Add(Field("Audio calls", mode));
                var speech = Stack(Text("Voice calls require local Whisper in Models → Voice. Transcripts go to the agent’s model."),
                    Field("Trusted speech executable", synthesizer), Field("Voice name", voice));
                speech.IsVisible = mode.SelectedIndex > 0;
                mode.SelectionChanged += (_, _) => speech.IsVisible = mode.SelectedIndex > 0;
                form.Children.Add(speech);
            }
            else form.Children.Add(name == "mattermost" ? follow : mention);
            form.Children.Add(Field("Account label · optional, no secrets", label));
            form.IsEnabled = owner == null;
            ChannelConfig Read() => new(name, Values(senders), Values(conversations), mention.IsChecked == true,
                Optional(server), Optional(account), int.Parse(Value(port)), follow.IsChecked == true, lark.IsChecked == true,
                Optional(subscribe), Optional(publish), authenticate.IsChecked == true, Optional(label),
                Optional(tenant), Optional(database), Optional(sender), mode.SelectedIndex > 0 ? new(Value(synthesizer),
                    mode.SelectedIndex == 1 ? SpeechBackend.EspeakNg : SpeechBackend.FfmpegFlite, Optional(voice)) : null);
            var control = ActionButton(owner == null ? "Start listener" : "Stop listener", async () =>
            {
                if (owner == null)
                {
                    var current = Read();
                    if (!await _shell.Actions.ConfirmAsync("Start " + platform + "?",
                        "Incoming messages will be sent to the agent’s model. Replies will be posted automatically to " +
                        string.Join(", ", current.Conversations) + ".", "Start listener")) return;
                    Host.SaveChannel(_agentId, current);
                    var session = Host.StartChannel(_agentId, current);
                    if (session.IsCompleted) await session;
                    else _ = _shell.GuardAsync(async () =>
                    {
                        try { await session; }
                        finally { if (!Token.IsCancellationRequested && _tab == "Channels") await LoadAsync(); }
                    });
                }
                else await Host.StopChannelAsync(name);
                await ReloadAsync();
            }, owner == null ? "primary" : "danger");
            control.IsEnabled = owner == null || owner == _agentId;
            var save = ActionButton("Save", async () =>
            {
                Host.SaveChannel(_agentId, Read());
                await ReloadAsync("Channel saved.");
            });
            save.IsEnabled = owner == null;
            Add(Card(Pair(Text(platform, "section"), Text(owner == null ? "Stopped" : "Listening with " + owner)),
                Text(name == "imessage" ? "Requires macOS, a local Messages database and imsg. Use comma-separated IDs."
                    : "Use comma-separated IDs. Set " + variables + " in your app environment."), form, Row(save, control)));
        }
    }
}
