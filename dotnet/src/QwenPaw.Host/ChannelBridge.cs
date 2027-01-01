using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Speech;
using QwenPaw.Telephony;

namespace QwenPaw.Host;

public sealed record ChannelSpeech(string Executable, SpeechBackend Backend, string? Voice = null);

public sealed record ChannelConfig(string Name, string[] Senders, string[] Conversations, bool RequireMention = true,
    string? Server = null, string? BotId = null, int Port = 6199, bool FollowThreads = false, bool UseLark = false,
    string? SubscribeTopic = null, string? PublishTopic = null, bool MqttAuth = false, string? AccountLabel = null,
    string? TenantId = null, string? MessageDatabase = null, string? MessageSender = null, ChannelSpeech? Speech = null)
{
    public static IReadOnlyList<(string Id, string Title, string Credentials)> Platforms { get; } =
    [
        ("telegram", "Telegram", "TELEGRAM_BOT_TOKEN"),
        ("slack", "Slack", "SLACK_BOT_TOKEN and SLACK_APP_TOKEN"),
        ("discord", "Discord", "DISCORD_TOKEN"),
        ("matrix", "Matrix", "MATRIX_ACCESS_TOKEN"),
        ("mattermost", "Mattermost", "MATTERMOST_BOT_TOKEN"),
        ("onebot", "OneBot v11", "ONEBOT_ACCESS_TOKEN"),
        ("dingtalk", "DingTalk", "DINGTALK_CLIENT_ID and DINGTALK_CLIENT_SECRET"),
        ("feishu", "Feishu / Lark", "FEISHU_APP_ID and FEISHU_APP_SECRET"),
        ("qq", "QQ Bot", "QQ_APP_ID and QQ_CLIENT_SECRET"),
        ("wecom", "WeCom", "WECOM_BOT_ID and WECOM_SECRET"),
        ("mqtt", "MQTT", "MQTT_USERNAME and MQTT_PASSWORD for authenticated brokers"),
        ("wechat", "WeChat Personal · iLink", "WECHAT_BOT_TOKEN"),
        ("yuanbao", "Yuanbao", "YUANBAO_APP_ID and YUANBAO_APP_SECRET"),
        ("xiaoyi", "XiaoYi", "XIAOYI_AK, XIAOYI_SK and XIAOYI_AGENT_ID"),
        ("azure_bot", "Azure Bot", "AZURE_BOT_APP_ID and AZURE_BOT_APP_PASSWORD"),
        ("imessage", "iMessage", "macOS Messages database and imsg executable"),
        ("voice", "Twilio Voice", "TWILIO_ACCOUNT_SID and TWILIO_AUTH_TOKEN"),
        ("sip", "SIP gateway", "SIP_BRIDGE_TOKEN")
    ];

    public static int DefaultPort(string name) => name switch
    {
        "azure_bot" => 3978, "sip" => 5061, "voice" => 8080, _ => 6199
    };

    public void Validate()
    {
        if (!Platforms.Any(p => p.Id == Name)) throw new ArgumentException("Unsupported messaging channel.");
        if (Senders.Concat(Conversations).Any(id => string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl)))
            throw new ArgumentException("Choose exact sender and conversation IDs.");
        if (AccountLabel != null && (string.IsNullOrWhiteSpace(AccountLabel) || AccountLabel.Length > 64 ||
            AccountLabel.Any(char.IsControl)))
            throw new ArgumentException("Choose a short non-secret account label.");
        if (Name != "mqtt" && (SubscribeTopic != null || PublishTopic != null || MqttAuth))
            throw new ArgumentException("Only MQTT supports topic filters and broker credentials.");
        if (Name == "mqtt")
        {
            if (!Uri.TryCreate(Server, UriKind.Absolute, out var broker))
                throw new ArgumentException("Use an mqtts:// broker URI or a local mqtt:// IP address.");
            // Validate broker and topic routing without reading credentials or opening a socket.
            using var check = new MqttChannel(new(Senders, Conversations), broker, SubscribeTopic!, PublishTopic!);
        }
        else if (Name is "matrix" or "mattermost")
        {
            if (!Uri.TryCreate(Server, UriKind.Absolute, out var uri) || uri.UserInfo != "" ||
                uri.Query != "" || uri.Fragment != "" || uri.Host == "" ||
                !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
                throw new ArgumentException("Use an HTTPS or loopback HTTP server URL without credentials.");
        }
        else if (Name == "voice")
        {
            if (!Uri.TryCreate(Server, UriKind.Absolute, out var uri))
                throw new ArgumentException("Choose the public HTTPS address of the Twilio proxy.");
            TwilioVoiceChannel.ValidatePublicBaseUri(uri);
        }
        else if (Server != null) throw new ArgumentException("This channel does not use a custom server.");
        if (Name is "voice" or "sip" or "azure_bot" && Port is < 1 or > 65535)
            throw new ArgumentException("Use a loopback port from 1 to 65535.");
        if (Name == "azure_bot") AzureBotChannel.ValidateTenant(TenantId);
        else if (TenantId != null) throw new ArgumentException("A tenant ID only applies to Azure Bot.");
        if (Name == "imessage")
        {
            foreach (var path in new[] { MessageDatabase, MessageSender })
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                    Path.GetFullPath(path) != path || path.Any(char.IsControl))
                    throw new ArgumentException("Enter absolute paths for the Messages database and imsg executable.");
            if (MessageDatabase == MessageSender) throw new ArgumentException("Choose two distinct iMessage files.");
        }
        else if (MessageDatabase != null || MessageSender != null)
            throw new ArgumentException("Only iMessage uses local database and sender paths.");
        if (Speech != null && (Name != "sip" || !Enum.IsDefined(Speech.Backend) ||
            string.IsNullOrWhiteSpace(Speech.Executable) || !Path.IsPathFullyQualified(Speech.Executable)))
            throw new ArgumentException("A SIP speech engine requires a trusted local executable.");
        if (Name == "matrix" && (BotId is not ['@', ..] || BotId.IndexOf(':') < 2 || BotId.EndsWith(':')
            || BotId.Any(char.IsWhiteSpace))) throw new ArgumentException("Enter a full Matrix bot ID such as @bot:example.org.");
        if (Name == "onebot" && (!long.TryParse(BotId, out long id) || id <= 0 || Port is < 1 or > 65535))
            throw new ArgumentException("OneBot needs a positive QQ account number and a port from 1 to 65535.");
        if (Name is not ("matrix" or "onebot") && BotId != null)
            throw new ArgumentException("This channel discovers its own account ID.");
        if (Name != "mattermost" && FollowThreads)
            throw new ArgumentException("Following group threads is a Mattermost option.");
        if (Name != "feishu" && UseLark)
            throw new ArgumentException("Use Lark only with the Feishu adapter.");
    }

    internal string? AccountScope()
    {
        var identity = Name switch
        {
            "dingtalk" => Environment.GetEnvironmentVariable("DINGTALK_CLIENT_ID"),
            "feishu" => Environment.GetEnvironmentVariable("FEISHU_APP_ID"),
            "qq" => Environment.GetEnvironmentVariable("QQ_APP_ID"),
            "wecom" => Environment.GetEnvironmentVariable("WECOM_BOT_ID"),
            "yuanbao" => Environment.GetEnvironmentVariable("YUANBAO_APP_ID"),
            "xiaoyi" => Environment.GetEnvironmentVariable("XIAOYI_AGENT_ID"),
            "azure_bot" => JsonSerializer.Serialize(new[] { AzureBotChannel.ValidateTenant(TenantId),
                Environment.GetEnvironmentVariable("AZURE_BOT_APP_ID") }),
            "imessage" => MessageDatabase,
            "voice" => Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID"),
            "sip" => Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "mqtt" => JsonSerializer.Serialize(new[] { SubscribeTopic, PublishTopic }),
            _ => BotId
        };
        if (AccountLabel != null) identity = JsonSerializer.Serialize(new[] { identity, AccountLabel });
        if (Server == null && identity == null) return null;
        var service = UseLark ? "lark" : Name;
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { service, Server == null ? null : new Uri(Server).AbsoluteUri.TrimEnd('/'), identity })));
    }

    public ITextChannel Open(string? since = null, ISipSpeech? speech = null)
    {
        Validate();
        if (Senders.Length == 0 || Conversations.Length == 0)
            throw new ArgumentException("Choose authorized senders and conversations before connecting.");
        if (Speech != null && speech == null)
            throw new InvalidOperationException("Set up a local speech engine before accepting SIP calls.");
        var access = new ChannelAccess(Senders, Conversations);
        return Name switch
        {
            "telegram" => new TelegramChannel(access, RequireMention),
            "slack" => new SlackChannel(access, RequireMention),
            "discord" => new DiscordChannel(access, RequireMention),
            "matrix" => new MatrixChannel(access, new Uri(Server!), BotId!, RequireMention, since: since),
            "mattermost" => new MattermostChannel(access, new Uri(Server!), FollowThreads),
            "onebot" => new OneBotChannel(access, long.Parse(BotId!), Port, RequireMention),
            "dingtalk" => new DingTalkChannel(access, RequireMention),
            "feishu" => new FeishuChannel(access, RequireMention, useLark: UseLark),
            "qq" => new QQChannel(access, RequireMention),
            "wecom" => new WeComChannel(access),
            "mqtt" => new MqttChannel(access, new Uri(Server!), SubscribeTopic!, PublishTopic!,
                usernameVariable: MqttAuth ? "MQTT_USERNAME" : null, passwordVariable: MqttAuth ? "MQTT_PASSWORD" : null),
            "wechat" => new WeChatChannel(access),
            "yuanbao" => new YuanbaoChannel(access, RequireMention),
            "xiaoyi" => new XiaoYiChannel(access),
            "azure_bot" => new AzureBotChannel(new(Senders, Conversations), Port, RequireMention, TenantId),
            "imessage" => new IMessageChannel(new(Senders, Conversations), MessageDatabase!, MessageSender!),
            "voice" => new TwilioVoiceChannel(new(Senders, Conversations), new Uri(Server!), Port),
            "sip" => new SipChannel(new(Senders, Conversations), Port, speech),
            _ => throw new ArgumentException("Unsupported messaging channel.")
        };
    }
}

public sealed class ChannelBridge(PawHost host, string agentId, ITextChannel channel, string? account = null) : IChannelHandler
{
    private readonly string _scope = host.Store.VariableScope(agentId);
    private readonly SemaphoreSlim _queue = new(channel.Name is "voice" or "sip" ? 4 : 1);
    private readonly Dictionary<(string Session, string Sender), CallQueue> _lines = [];
    private sealed class CallQueue
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Waiters;
    }

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        if (message.Channel != channel.Name || string.IsNullOrWhiteSpace(message.Text) ||
            string.IsNullOrWhiteSpace(message.EventId) || string.IsNullOrWhiteSpace(message.SessionId))
            throw new InvalidOperationException("An incoming message must have a matching channel and identity.");
        if (message.Channel == "wechat" && string.IsNullOrWhiteSpace(message.Target.ThreadId)) return;
        if (message.Channel is not ("voice" or "sip"))
        {
            await ReplyAsync(message, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A slow call must not prevent a different caller from being heard. Preserve
        // the order within each call, including an interruption of an earlier turn.
        var key = (message.SessionId, message.SenderId);
        CallQueue line;
        lock (_lines)
        {
            if (!_lines.TryGetValue(key, out line!)) _lines.Add(key, line = new());
            line.Waiters++;
        }
        try
        {
            await line.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await ReplyAsync(message, cancellationToken).ConfigureAwait(false); }
            finally { line.Gate.Release(); }
        }
        finally
        {
            lock (_lines)
                if (--line.Waiters == 0) _lines.Remove(key);
        }
    }

    private async Task ReplyAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        var task = channel as XiaoYiChannel;
        bool finishing = false;
        await _queue.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PawHost.ValidateId(channel.Name);
            using var workspace = Runtime.WorkspaceLease.Acquire(host.Root, agentId);
            var session = account == null ? message.SessionId : account + ":" + message.SessionId;
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new[] { agentId, message.Channel, session, message.SenderId, message.EventId }))));
            var key = "received:" + digest;
            // Coalesce the same event across listeners while the model is still running.
            using var processing = host.Store.BeginChannelEvent(_scope, digest, out bool first);
            if (!first) return;
            if (host.Store.Received(agentId, _scope, key))
            {
                finishing = true;
                if (task != null) await task.FinishAsync(message.Target, XiaoYiOutcome.Completed, cancellationToken);
                return;
            }
            var chat = host.Store.FindChat(agentId, session, message.SenderId, message.Channel);
            if (chat == null)
            {
                chat = ChatSpec.Create(agentId, $"{channel.Name} · {message.SenderId}", session,
                    message.SenderId, message.Channel, "channel") with { GroupId = channel.Name };
                host.Store.SaveChat(chat);
            }
            var run = host.Runtime.Start(chat.Id, message.Text, options: new(false, false, false, false));
            using var registration = cancellationToken.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
            var outcome = await run.Completion.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (outcome.State != RunState.Completed) throw new InvalidOperationException("The channel run failed.");
            var reply = host.Store.Messages(chat.Id, outcome.Id).LastOrDefault(row =>
                row.Message.Role == Role.Assistant && !row.Message.IsPartial)?.Message;
            if (reply == null) throw new InvalidOperationException("The channel model produced no reply.");
            var text = EvictionIndex.VisibleText(reply);
            var now = DateTimeOffset.UtcNow;
            var silent = string.IsNullOrWhiteSpace(text);
            var receipt = new Storage.DeliveryReceipt(Guid.NewGuid().ToString("N"), agentId, channel.Name, chat.Id, outcome.Id,
                silent ? Storage.DeliveryState.NoReply : Storage.DeliveryState.Sending, now, silent ? now : null);
            using var lease = host.Store.DeliveryLease(receipt.Id);
            if (!host.Store.TryClaimDelivery(_scope, key, receipt)) return;
            finishing = true;
            if (silent)
            {
                if (task != null) await task.FinishAsync(message.Target, XiaoYiOutcome.Completed, cancellationToken);
                return;
            }
            int accepted;
            string? reason;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var acknowledgements = await channel.SendAsync(message.Target, text, cancellationToken).ConfigureAwait(false);
                var local = message.Channel is "xiaoyi" or "imessage" or "voice" or "sip";
                accepted = local ? 0 : acknowledgements.Count(id => !string.IsNullOrWhiteSpace(id));
                reason = local ? "local_only" : accepted == 0 || accepted != acknowledgements.Count
                    ? "missing_acknowledgement" : null;
            }
            catch (Exception ex)
            {
                host.Store.FinishDelivery(_scope, receipt, 0,
                    ex is OperationCanceledException ? "cancelled" : "transport_error");
                throw;
            }
            host.Store.FinishDelivery(_scope, receipt, accepted, reason);
            if (reason == null && message.Channel is not ("wechat" or "xiaoyi" or "voice" or "sip" or "azure_bot"))
                host.RememberDestination(agentId, channel, message.Target, chat.Id);
        }
        catch (Exception ex) when (task != null && !finishing)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await task.FinishAsync(message.Target,
                ex is OperationCanceledException ? XiaoYiOutcome.Canceled : XiaoYiOutcome.Failed, cleanup.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
        finally { _queue.Release(); }
    }
}

public sealed partial class PawHost
{
    private readonly Lock _channelLock = new();
    private readonly Dictionary<string, ChannelSession> _listeners = new();
    private sealed record ChannelSession(string AgentId, CancellationTokenSource Stop, Task Completion);

    public string? ListeningAgent(string name)
    {
        lock (_channelLock) return _listeners.GetValueOrDefault(name)?.AgentId;
    }

    public Task StartChannel(string agentId, ChannelConfig config)
    {
        Agent(agentId);
        lock (_channelLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listeners.ContainsKey(config.Name))
                throw new InvalidOperationException("This channel is already in use.");
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var running = ListenAsync(agentId, config, stop.Token);
            _listeners.Add(config.Name, new(agentId, stop, running));
            return ObserveChannelAsync(config.Name, running, stop);
        }
    }

    private async Task ObserveChannelAsync(string name, Task running, CancellationTokenSource stop)
    {
        try { await running.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            lock (_channelLock)
            {
                _listeners.Remove(name);
                stop.Dispose();
            }
        }
    }

    public async Task StopChannelAsync(string name)
    {
        ChannelSession? item;
        lock (_channelLock)
        {
            if (!_listeners.TryGetValue(name, out item)) return;
            item.Stop.Cancel();
        }
        try { await item.Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task DrainChannelsAsync()
    {
        Task[] running;
        lock (_channelLock) running = _listeners.Values.Select(x => x.Completion).ToArray();
        await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public ChannelConfig Channel(string agentId, string name) =>
        Store.Setting($"channel:{agentId}:{name}") is { } json
            ? JsonSerializer.Deserialize<ChannelConfig>(json)! : new(name, [], [], Port: ChannelConfig.DefaultPort(name));

    public void SaveChannel(string agentId, ChannelConfig config)
    {
        Agent(agentId);
        config.Validate();
        _ = SipOptions(agentId, config);
        Store.SetSetting($"channel:{agentId}:{config.Name}", JsonSerializer.Serialize(config));
    }

    private SipSpeechOptions? SipOptions(string agentId, ChannelConfig config)
    {
        if (config.Speech is not { } settings) return null;
        if (Voice(agentId) is not { Local: { } whisper, Remote: null })
            throw new InvalidOperationException("Set up local Whisper in Models → Voice before enabling SIP audio.");
        return new SipSpeechOptions(whisper, settings.Executable, settings.Backend, settings.Voice).Validate();
    }

    public async Task ListenAsync(string agentId, ChannelConfig config, CancellationToken token)
    {
        Agent(agentId);
        config.Validate();
        var scope = config.AccountScope();
        var cursor = $"matrix-since:{agentId}:{scope}";
        var speech = SipOptions(agentId, config);
        using var channel = config.Open(config.Name == "matrix" ? Store.Setting(cursor) : null,
            speech == null ? null : new LocalSipSpeech(speech));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        try { await channel.RunAsync(new ChannelBridge(this, agentId, channel, scope), linked.Token).ConfigureAwait(false); }
        finally
        {
            ForgetDestination(agentId, channel);
            if (channel is MatrixChannel { NextBatch: { } since }) Store.SetSetting(cursor, since);
        }
    }
}
