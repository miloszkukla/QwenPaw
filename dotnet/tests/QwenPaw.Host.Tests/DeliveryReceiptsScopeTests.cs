using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class DeliveryReceiptsTests
{
    private static Transport Unacknowledged(string name = "telegram") => new(name)
    {
        Send = _ => Task.FromResult<IReadOnlyList<string>>([])
    };

    [Theory]
    [InlineData("xiaoyi")]
    [InlineData("imessage")]
    [InlineData("voice")]
    [InlineData("sip")]
    public async Task ALocalWriteHandleIsNeverCountedAsRemoteConfirmation(string platform)
    {
        using var channel = new Transport(platform);
        var bridge = new ChannelBridge(_host, "default", channel);
        var input = Event with { Channel = platform };
        await bridge.HandleAsync(input, Token);
        await bridge.HandleAsync(input, Token);
        var receipt = Assert.Single(_host.DeliveryReceipts("default", platform, unresolvedOnly: true));
        Assert.Equal(DeliveryState.Uncertain, receipt.State);
        Assert.Equal(0, receipt.AcknowledgementCount);
        Assert.Equal("local_only", receipt.Reason);
        Assert.Equal(1, channel.Attempts);
    }

    [Theory]
    [InlineData("INSERT")]
    [InlineData("UPDATE")]
    public async Task FailureToPersistAnOutcomeNeverAllowsASecondSend(string operation)
    {
        using var channel = new Transport();
        var bridge = new ChannelBridge(_host, "default", channel);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER offline_failure BEFORE {operation} ON settings
            WHEN NEW.key GLOB 'delivery:channel:v1:*'
            BEGIN SELECT RAISE(ABORT, 'fixture failure'); END
            """;
        command.ExecuteNonQuery();
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.HandleAsync(Event, Token));
        command.CommandText = "DROP TRIGGER offline_failure";
        command.ExecuteNonQuery();
        if (operation == "INSERT")
        {
            Assert.Null(_host.Store.Setting(LegacyKey(Event)));
            Assert.Empty(_host.DeliveryReceipts("default"));
            Assert.Equal(0, channel.Attempts);
        }
        else
        {
            Assert.NotNull(_host.Store.Setting(LegacyKey(Event)));
            var receipt = Assert.Single(_host.DeliveryReceipts("default"));
            Assert.Equal(DeliveryState.Uncertain, receipt.State);
            Assert.Equal("interrupted", receipt.Reason);
            Assert.Equal(1, channel.Attempts);
        }
        await bridge.HandleAsync(Event, Token);
        Assert.Equal(1, channel.Attempts);
        Assert.Single(_host.DeliveryReceipts("default"));
    }

    [Fact]
    public async Task RecreatedAgentCannotReadOrResolvePriorClaimsAndStaleListenersCannotSend()
    {
        var agent = new AgentProfile("news", "News", "", "codex");
        _host.SaveAgent(agent, create: true);
        using var channel = Unacknowledged();
        var old = new ChannelBridge(_host, agent.Id, channel);
        await old.HandleAsync(Event, Token);
        var receipt = Assert.Single(_host.DeliveryReceipts(agent.Id));
        var key = ReceiptKey(receipt);
        Assert.Empty(_host.DeliveryReceipts("default"));
        Assert.Null(_host.GetDeliveryReceipt("default", receipt.Id));
        Assert.Throws<KeyNotFoundException>(() => _host.ResolveDeliveryReceipt("default", receipt.Id, "wrong agent"));
        _host.ResolveDeliveryReceipt(agent.Id, receipt.Id, "owner note");
        await _host.DeleteAgentAsync(agent.Id);
        Assert.Null(_host.Store.Setting(key));
        _host.SaveAgent(agent, create: true);
        Assert.Empty(_host.DeliveryReceipts(agent.Id));
        Assert.Null(_host.GetDeliveryReceipt(agent.Id, receipt.Id));
        Assert.Throws<KeyNotFoundException>(() => _host.ResolveDeliveryReceipt(agent.Id, receipt.Id, "new owner"));
        var next = Event with { EventId = "fresh" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.HandleAsync(next, Token));
        Assert.Empty(_host.Store.Chats(agent.Id));

        var fresh = new ChannelBridge(_host, agent.Id, channel);
        await fresh.HandleAsync(Event, Token);
        Assert.Empty(_host.DeliveryReceipts(agent.Id));
        await fresh.HandleAsync(next, Token);
        var latest = Assert.Single(_host.DeliveryReceipts(agent.Id));
        Assert.NotEqual(receipt.Id, latest.Id);
        Assert.Null(latest.ResolutionNote);
        Assert.Equal(2, channel.Attempts);
    }

    [Fact]
    public async Task NewestFirstPagingAndFiltersAreExactAndPrivate()
    {
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        using var telegram = Unacknowledged();
        using var other = new Transport("slack");
        var first = new ChannelBridge(_host, "default", telegram);
        var second = new ChannelBridge(_host, "default", other);
        await first.HandleAsync(Event, Token);
        var oldest = Assert.Single(_host.DeliveryReceipts("default"));
        await second.HandleAsync(Event with { Channel = "slack" }, Token);
        var slack = Assert.Single(_host.DeliveryReceipts("default", "slack"));
        await first.HandleAsync(Event with { EventId = "next" }, Token);
        await new ChannelBridge(_host, "editor", telegram).HandleAsync(Event, Token);
        var editor = Assert.Single(_host.DeliveryReceipts("editor"));
        var newest = Assert.Single(_host.DeliveryReceipts("default", limit: 1));
        Assert.Equal(new[] { newest, slack, oldest }, _host.DeliveryReceipts("default"));
        Assert.Equal(slack, Assert.Single(_host.DeliveryReceipts("default", limit: 1, offset: 1)));
        Assert.Empty(_host.DeliveryReceipts("default", limit: 1, offset: 3));
        Assert.Equal(oldest, Assert.Single(_host.DeliveryReceipts("default", "telegram", offset: 1)));
        Assert.Empty(_host.DeliveryReceipts("default", "Telegram"));
        Assert.Equal(new[] { newest, oldest }, _host.DeliveryReceipts("default", unresolvedOnly: true));
        _host.ResolveDeliveryReceipt("default", newest.Id, "Reviewed");
        Assert.Equal(oldest, Assert.Single(_host.DeliveryReceipts("default", unresolvedOnly: true)));
        Assert.Null(_host.GetDeliveryReceipt("default", editor.Id));
        Assert.Null(_host.GetDeliveryReceipt("default", "../../unknown"));
        Assert.Null(_host.GetDeliveryReceipt("default", Guid.NewGuid().ToString("N")));
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.DeliveryReceipts("default", limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.DeliveryReceipts("default", limit: 1001));
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.DeliveryReceipts("default", offset: -1));
        Assert.Throws<ArgumentException>(() => _host.DeliveryReceipts("default", "*"));
    }

    [Fact]
    public async Task NotesRequireExplicitBoundedPlainTextAndRejectObviousCredentials()
    {
        using var channel = Unacknowledged();
        await new ChannelBridge(_host, "default", channel).HandleAsync(Event, Token);
        var receipt = Assert.Single(_host.DeliveryReceipts("default"));
        string[] unsafeNotes =
        [
            "", "  \r\n  ", "\0", "Injected \u001b[31m", "Bad surrogate \ud800.",
            new string('x', DeliveryReceipt.MaxNoteLength + 1),
            "Authorization: Bearer synthetic", "https://name:pass@example.invalid/page", "password=secret",
            "https://token@example.invalid", "Basic dXNlcjpzdHViMQ==", "access_token: fake", """{"api_key":"fake"}""", "sk-fakekey0000000000", "123456:example_key000000000000",
            "-----BEGIN RSA PRIVATE KEY-----", "eyJheader.eyJbody.signature"
        ];
        foreach (var note in unsafeNotes)
        {
            Assert.Throws<ArgumentException>(() => _host.ResolveDeliveryReceipt("default", receipt.Id, note));
            Assert.Equal(receipt, _host.GetDeliveryReceipt("default", receipt.Id));
        }
        var maximum = new string('字', DeliveryReceipt.MaxNoteLength);
        var resolved = _host.ResolveDeliveryReceipt("default", receipt.Id, maximum);
        Assert.Equal(maximum, resolved.ResolutionNote);
        var amended = _host.ResolveDeliveryReceipt("default", receipt.Id, "  Basic check 🐾\nConfirmed manually.  ");
        Assert.Equal("Basic check 🐾\nConfirmed manually.", amended.ResolutionNote);
        Assert.Equal(receipt, amended with { ResolutionNote = null, ResolvedAt = null });
        Assert.Equal(1, channel.Attempts);
    }

    [Fact]
    public async Task BackupHasNoLiveSenderInItsNewProfileEvenWhileTheOriginalIsSending()
    {
        using var channel = new Transport();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Send = async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ["private-receipt"];
        };
        var owner = new ChannelBridge(_host, "default", channel);
        var pending = owner.HandleAsync(Event, Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var copy = Path.Combine(_root.FullName, "copy");
            _host.Store.Backup(Path.Combine(copy, "qwenpaw.db"));
            await using var separate = new PawHost(copy, _loop);
            var snapshot = Assert.Single(separate.DeliveryReceipts("default"));
            Assert.Equal(DeliveryState.Uncertain, snapshot.State);
            Assert.Equal("interrupted", snapshot.Reason);
            separate.ResolveDeliveryReceipt("default", snapshot.Id, "Copy reviewed");
            await new ChannelBridge(separate, "default", channel).HandleAsync(Event, Token);
            var live = _host.GetDeliveryReceipt("default", snapshot.Id);
            Assert.NotNull(live);
            Assert.Equal(DeliveryState.Sending, live.State);
            Assert.Null(live.ResolvedAt);
        }
        finally { release.TrySetResult(); }
        await pending;
        Assert.Equal(DeliveryState.Confirmed, Assert.Single(_host.DeliveryReceipts("default")).State);
        Assert.Equal(1, channel.Attempts);
    }

    [Fact]
    public async Task AnotherHostCannotDeleteAnAgentWhileItsTransportIsSending()
    {
        var agent = new AgentProfile("editor", "Editor", "", "codex");
        _host.SaveAgent(agent, create: true);
        await using var observer = new PawHost(_root.FullName, _loop);
        using var channel = new Transport();
        channel.Send = async _ =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => observer.DeleteAgentAsync(agent.Id));
            return ["private-ack"];
        };
        await new ChannelBridge(_host, agent.Id, channel).HandleAsync(Event, Token);
        Assert.Equal(DeliveryState.Confirmed, Assert.Single(observer.DeliveryReceipts(agent.Id)).State);
        await observer.DeleteAgentAsync(agent.Id);
        Assert.DoesNotContain(_host.Store.Agents(), existing => existing.Id == agent.Id);
    }

    [Fact]
    public async Task DeletingAChatRetainsTheFenceAndReviewableReceiptWithoutTheTranscript()
    {
        using var channel = Unacknowledged();
        var bridge = new ChannelBridge(_host, "default", channel);
        await bridge.HandleAsync(Event, Token);
        var receipt = Assert.Single(_host.DeliveryReceipts("default"));
        await _host.DeleteConversationAsync(receipt.ChatId);
        Assert.Empty(_host.Store.Chats("default"));
        Assert.Equal(receipt, _host.GetDeliveryReceipt("default", receipt.Id));
        var reviewed = _host.ResolveDeliveryReceipt("default", receipt.Id, "Verified separately");
        Assert.False(reviewed.NeedsReview);
        await bridge.HandleAsync(Event, Token);
        Assert.Empty(_host.Store.Chats("default"));
        Assert.Equal(1, channel.Attempts);
    }
}
