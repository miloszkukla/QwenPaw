using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Host;

public sealed record ChannelConfig(string Name, string[] Senders, string[] Conversations, bool RequireMention = true,
    string? Server = null, string? BotId = null, int Port = 6199, bool FollowThreads = false, bool UseLark = false,
    string? SubscribeTopic = null, string? PublishTopic = null, bool MqttAuth = false, string? AccountLabel = null)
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
        ("xiaoyi", "XiaoYi", "XIAOYI_AK, XIAOYI_SK and XIAOYI_AGENT_ID")
    ];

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
        else if (Server != null) throw new ArgumentException("This channel does not use a custom server.");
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
            "mqtt" => JsonSerializer.Serialize(new[] { SubscribeTopic, PublishTopic }),
            _ => BotId
        };
        if (AccountLabel != null) identity = JsonSerializer.Serialize(new[] { identity, AccountLabel });
        if (Server == null && identity == null) return null;
        var service = UseLark ? "lark" : Name;
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { service, Server == null ? null : new Uri(Server).AbsoluteUri.TrimEnd('/'), identity })));
    }

    public ITextChannel Open(string? since = null)
    {
        Validate();
        if (Senders.Length == 0 || Conversations.Length == 0)
            throw new ArgumentException("Choose authorized senders and conversations before connecting.");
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
            _ => throw new ArgumentException("Unsupported messaging channel.")
        };
    }
}

public sealed class ChannelBridge(PawHost host, string agentId, ITextChannel channel, string? account = null) : IChannelHandler
{
    private readonly SemaphoreSlim _queue = new(1, 1);

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        if (message.Channel != channel.Name || string.IsNullOrWhiteSpace(message.Text) ||
            string.IsNullOrWhiteSpace(message.EventId) || string.IsNullOrWhiteSpace(message.SessionId))
            throw new InvalidOperationException("An incoming message must have a matching channel and identity.");
        if (message.Channel == "wechat" && string.IsNullOrWhiteSpace(message.Target.ThreadId)) return;
        var task = channel as XiaoYiChannel;
        bool finishing = false;
        await _queue.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = account == null ? message.SessionId : account + ":" + message.SessionId;
            var key = "received:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new[] { agentId, message.Channel, session, message.SenderId, message.EventId }))));
            if (host.Store.Setting(key) != null)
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
            // Record the delivery claim before sending. A transport failure may represent partial delivery.
            host.Store.SetSetting(key, outcome.Id);
            var text = EvictionIndex.VisibleText(reply);
            finishing = true;
            if (string.IsNullOrWhiteSpace(text))
            {
                if (task != null) await task.FinishAsync(message.Target, XiaoYiOutcome.Completed, cancellationToken);
                return;
            }
            await channel.SendAsync(message.Target, text, cancellationToken).ConfigureAwait(false);
            if (message.Channel is not ("wechat" or "xiaoyi"))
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
            ? JsonSerializer.Deserialize<ChannelConfig>(json)! : new(name, [], []);

    public void SaveChannel(string agentId, ChannelConfig config)
    {
        Agent(agentId);
        config.Validate();
        Store.SetSetting($"channel:{agentId}:{config.Name}", JsonSerializer.Serialize(config));
    }

    public async Task ListenAsync(string agentId, ChannelConfig config, CancellationToken token)
    {
        Agent(agentId);
        config.Validate();
        var scope = config.AccountScope();
        var cursor = $"matrix-since:{agentId}:{scope}";
        using var channel = config.Open(config.Name == "matrix" ? Store.Setting(cursor) : null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        try { await channel.RunAsync(new ChannelBridge(this, agentId, channel, scope), linked.Token).ConfigureAwait(false); }
        finally
        {
            ForgetDestination(agentId, channel);
            if (channel is MatrixChannel { NextBatch: { } since }) Store.SetSetting(cursor, since);
        }
    }
}
