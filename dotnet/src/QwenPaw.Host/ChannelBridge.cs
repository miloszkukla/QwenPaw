using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Host;

public sealed record ChannelConfig(string Name, string[] Senders, string[] Conversations, bool RequireMention = true)
{
    public ITextChannel Open()
    {
        if (Senders.Length == 0 || Conversations.Length == 0)
            throw new ArgumentException("Choose authorized senders and conversations before connecting.");
        var access = new ChannelAccess(Senders, Conversations);
        return Name switch
        {
            "telegram" => new TelegramChannel(access, RequireMention),
            "slack" => new SlackChannel(access, RequireMention),
            _ => throw new ArgumentException("Unsupported messaging channel.")
        };
    }
}

public sealed class ChannelBridge(PawHost host, string agentId, ITextChannel channel) : IChannelHandler
{
    private readonly SemaphoreSlim _queue = new(1, 1);

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        if (message.Channel != channel.Name || string.IsNullOrWhiteSpace(message.Text) ||
            string.IsNullOrWhiteSpace(message.EventId) || string.IsNullOrWhiteSpace(message.SessionId))
            throw new InvalidOperationException("An incoming message must have a matching channel and identity.");
        await _queue.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var key = "received:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new[] { agentId, message.Channel, message.SessionId, message.SenderId, message.EventId }))));
            if (host.Store.Setting(key) != null) return;
            var chat = host.Store.FindChat(agentId, message.SessionId, message.SenderId, message.Channel);
            if (chat == null)
            {
                chat = ChatSpec.Create(agentId, $"{channel.Name} · {message.SenderId}", message.SessionId,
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
            await channel.SendAsync(message.Target, EvictionIndex.VisibleText(reply), cancellationToken).ConfigureAwait(false);
        }
        finally { _queue.Release(); }
    }
}

public sealed partial class PawHost
{
    public ChannelConfig Channel(string agentId, string name) =>
        Store.Setting($"channel:{agentId}:{name}") is { } json
            ? JsonSerializer.Deserialize<ChannelConfig>(json)! : new(name, [], []);

    public void SaveChannel(string agentId, ChannelConfig config)
    {
        Agent(agentId);
        if (config.Name is not ("telegram" or "slack")) throw new ArgumentException("Unsupported channel.");
        Store.SetSetting($"channel:{agentId}:{config.Name}", JsonSerializer.Serialize(config));
    }

    public async Task ListenAsync(string agentId, ChannelConfig config, CancellationToken token)
    {
        Agent(agentId);
        using var channel = config.Open();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await channel.RunAsync(new ChannelBridge(this, agentId, channel), linked.Token).ConfigureAwait(false);
    }
}
