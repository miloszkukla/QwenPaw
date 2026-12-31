using System.Net.WebSockets;

namespace QwenPaw.Channels.Tests;

public sealed class SlackChannelTests
{
    private static readonly ChannelAccess Access = new(["U1"], ["C1", "D1"]);
    private const string SocketUrl = "wss://wss-primary.slack.com/link/?ticket=offline";

    private static object Envelope(string id, string channel = "C1", string sender = "U1",
        string team = "T1", string text = "hello", string? thread = null, string? bot = null,
        string type = "message", string? timestamp = null, string? subtype = null) =>
        new
        {
            type = "events_api",
            envelope_id = id,
            payload = new
            {
                team_id = team,
                @event = new
                {
                    type, channel, user = sender, text, bot_id = bot, ts = timestamp ?? $"{id}.000001",
                    thread_ts = thread, subtype
                }
            }
        };

    private static FakeHttp SocketApi(BotEnvironment env, string url = SocketUrl) => new(request =>
    {
        if (request.Url.AbsoluteUri == "https://slack.com/api/auth.test")
        {
            Assert.Equal($"Bearer {env.Bot}", request.Authorization);
            return new { ok = true, user_id = "UBOT", team_id = "T1" };
        }
        Assert.Equal("https://slack.com/api/apps.connections.open", request.Url.AbsoluteUri);
        Assert.Equal($"Bearer {env.App}", request.Authorization);
        return new { ok = true, url };
    });

    private static SlackChannel Create(BotEnvironment env, FakeSocket socket, bool mention = true) =>
        new(Access, mention, env.BotVariable, env.AppVariable, SocketApi(env), (uri, _) =>
        {
            Assert.Equal(SocketUrl, uri.AbsoluteUri);
            return Task.FromResult<WebSocket>(socket);
        });

    [Fact]
    public async Task SocketFiltersByWorkspacePrincipalConversationAndMentionButAcknowledgesEveryEnvelope()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, new { type = "hello" },
            Envelope("1", team: "T2", text: "<@UBOT> hi"),
            Envelope("2", sender: "U2", text: "<@UBOT> hi"),
            Envelope("3", channel: "C2", text: "<@UBOT> hi"),
            Envelope("4", bot: "B1", text: "<@UBOT> hi"),
            Envelope("5", subtype: "message_changed", text: "<@UBOT> hi"),
            Envelope("6"), Envelope("7", channel: "D1"),
            Envelope("8", text: "<@UBOT> /help", thread: "7.001"),
            Envelope("9", type: "app_mention", text: "<@UBOT> /help", thread: "7.001", timestamp: "8.000001"),
            Envelope("10", type: "app_mention"));
        using var channel = Create(env, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(socket.Disposed);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => n.ToString()), socket.Acknowledged);
        Assert.Equal(["slack:dm:U1", "slack:thread:C1:7.001", "slack:ch:C1"],
            receiver.Received.Select(m => m.SessionId));
        Assert.False(receiver.Received[0].IsGroup);
        Assert.Equal(new ChannelTarget("D1"), receiver.Received[0].Target);
        Assert.Equal(new IncomingMessage("slack", "msg:C1:8.000001", "U1", "slack:thread:C1:7.001",
            new("C1", "7.001"), "/help", true), receiver.Received[1]);
    }

    [Fact]
    public async Task GroupThreadsAlwaysRequireAMention()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Envelope("1"), Envelope("2", thread: "1.001"));
        using var channel = Create(env, socket, false);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal("slack:ch:C1", Assert.Single(receiver.Received).SessionId);
        Assert.Equal(["1", "2"], socket.Acknowledged);
    }

    [Fact]
    public async Task FailedHostHandoffIsNotAcknowledgedAndCanBeRedelivered()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var first = new FakeSocket(stop, Envelope("1", channel: "D1"));
        var retry = new FakeSocket(stop, Envelope("1", channel: "D1"));
        using var channel = new SlackChannel(Access, true, env.BotVariable, env.AppVariable, SocketApi(env),
            (_, _) => Task.FromResult<WebSocket>(first.Disposed ? retry : first));
        var failing = new Receiver((_, _) => throw new IOException("Host queue unavailable"));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(failing, stop.Token));
        Assert.Empty(first.Acknowledged);
        Assert.True(first.Disposed);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(Assert.Single(failing.Received), Assert.Single(receiver.Received));
        Assert.Equal("1", Assert.Single(retry.Acknowledged));
    }

    [Theory]
    [InlineData("ws://wss-primary.slack.com/link")]
    [InlineData("wss://wss-primary.slack.com.example.org/link")]
    [InlineData("wss://not-slack.com/link")]
    public async Task RefusesUntrustedSocketEndpoints(string endpoint)
    {
        using var env = new BotEnvironment();
        using var channel = new SlackChannel(Access, true, env.BotVariable, env.AppVariable,
            SocketApi(env, endpoint), (_, _) => throw new InvalidOperationException("Unexpected connection"));
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), CancellationToken.None));
    }

    [Fact]
    public async Task SendUsesBotCredentialAndOriginalThreadWithoutRequiringAnAppToken()
    {
        using var env = new BotEnvironment();
        Environment.SetEnvironmentVariable(env.AppVariable, null);
        var http = new FakeHttp(request =>
        {
            Assert.Equal("https://slack.com/api/chat.postMessage", request.Url.AbsoluteUri);
            Assert.Equal($"Bearer {env.Bot}", request.Authorization);
            Assert.Equal("C1", request.Body.GetProperty("channel").GetString());
            Assert.Equal("3.000011", request.Body.GetProperty("thread_ts").GetString());
            Assert.Equal("reply", request.Body.GetProperty("text").GetString());
            Assert.False(request.Body.GetProperty("unfurl_links").GetBoolean());
            return new { ok = true, ts = "4.000011" };
        });
        using var channel = new SlackChannel(Access, true, env.BotVariable, env.AppVariable, http,
            (_, _) => throw new InvalidOperationException("Unexpected connection"));
        var receipts = await channel.SendAsync(new("C1", "3.000011"), "reply");
        Assert.Equal("4.000011", Assert.Single(receipts));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("C2"), "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("C1", "bad"), "x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.RunAsync(new Receiver(), CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task SocketDisabledFailsWithoutBusyReconnect()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, new { type = "disconnect", reason = "link_disabled" });
        using var channel = Create(env, socket);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.RunAsync(new Receiver(), stop.Token));
        Assert.True(socket.Disposed);
        Assert.Empty(socket.Acknowledged);
    }
}
