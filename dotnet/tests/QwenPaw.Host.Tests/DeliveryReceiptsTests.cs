using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class DeliveryReceiptsTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly IncomingMessage Event = new("telegram", "private-event", "private-sender", "private-session",
        new("private-target", "private-thread"), "private-request", true);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-receipt-");
    private readonly ReplyLoop _loop = new();
    private readonly PawHost _host;

    public DeliveryReceiptsTests() => _host = new(_root.FullName, _loop);

    private static string LegacyKey(IncomingMessage message, string? account = null)
    {
        var session = account == null ? message.SessionId : account + ":" + message.SessionId;
        var identity = new[] { "default", message.Channel, session, message.SenderId, message.EventId };
        return "received:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
    }

    private string ReceiptKey(DeliveryReceipt receipt) =>
        $"delivery:channel:v1:{receipt.AgentId}:{_host.Store.VariableScope(receipt.AgentId)}:{receipt.Id}";

    [Fact]
    public async Task PersistsBeforeSendingAndCoalescesTheEventAcrossHosts()
    {
        await using var observer = new PawHost(_root.FullName, _loop);
        using var channel = new Transport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Send = async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ["private-ack", "private-other-ack"];
        };
        var first = new ChannelBridge(_host, "default", channel, "private-account");
        var second = new ChannelBridge(observer, "default", channel, "private-account");
        var pending = first.HandleAsync(Event, Token);
        DeliveryReceipt live;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            live = Assert.Single(observer.DeliveryReceipts("default"));
            Assert.Equal(DeliveryState.Sending, live.State);
            Assert.Null(live.FinishedAt);
            Assert.False(live.NeedsReview);
            Assert.Empty(observer.DeliveryReceipts("default", unresolvedOnly: true));
            Assert.Equal(live, observer.GetDeliveryReceipt("default", live.Id));
            Assert.Equal(live.RunId, observer.Store.Setting(LegacyKey(Event, "private-account")));
            Assert.Throws<InvalidOperationException>(() => observer.ResolveDeliveryReceipt("default", live.Id, "Still live"));
            await second.HandleAsync(Event, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        finally { release.TrySetResult(); }
        await pending;
        await second.HandleAsync(Event, Token);
        var done = Assert.Single(observer.DeliveryReceipts("default"));
        Assert.Equal(live.Id, done.Id);
        Assert.Equal(DeliveryState.Confirmed, done.State);
        Assert.Equal(2, done.AcknowledgementCount);
        Assert.NotNull(done.FinishedAt);
        Assert.Equal(done.ChatId, Assert.Single(_host.Store.Chats("default")).Id);
        Assert.False(done.NeedsReview);
        Assert.Throws<InvalidOperationException>(() => observer.ResolveDeliveryReceipt("default", done.Id, "Already sent"));
        Assert.DoesNotContain("private-", _host.Store.Setting(ReceiptKey(done))!);
        Assert.Equal(1, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
    }

    [Fact]
    public async Task DuplicateDuringGenerationCannotStartASecondModelOrBypassAnOlderHostClaim()
    {
        await using var observer = new PawHost(_root.FullName, _loop);
        using var channel = new Transport();
        _loop.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new ChannelBridge(_host, "default", channel).HandleAsync(Event, Token);
        try
        {
            await _loop.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await new ChannelBridge(observer, "default", channel).HandleAsync(Event, Token)
                .WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Empty(observer.DeliveryReceipts("default"));
            observer.Store.SetSetting(LegacyKey(Event), "earlier-host-run");
        }
        finally { _loop.Pause.TrySetResult(); }
        await pending;
        Assert.Equal("earlier-host-run", _host.Store.Setting(LegacyKey(Event)));
        Assert.Empty(_host.DeliveryReceipts("default"));
        Assert.Equal(0, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
    }

    [Fact]
    public async Task LegacyFencesAndScopedAccountsSurviveRestart()
    {
        using var channel = new Transport();
        _host.Store.SetSetting(LegacyKey(Event), "old-run");
        _host.Store.SetSetting(LegacyKey(Event, "first"), "old-first-run");
        await using (var second = new PawHost(_root.FullName, _loop))
        {
            await new ChannelBridge(second, "default", channel).HandleAsync(Event, Token);
            await new ChannelBridge(second, "default", channel, "first").HandleAsync(Event, Token);
            Assert.Empty(second.DeliveryReceipts("default"));
            await new ChannelBridge(second, "default", channel, "second").HandleAsync(Event, Token);
        }
        await new ChannelBridge(_host, "default", channel, "second").HandleAsync(Event, Token);
        Assert.Equal(1, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
        Assert.Equal(DeliveryState.Confirmed, Assert.Single(_host.DeliveryReceipts("default")).State);
    }

    [Theory]
    [InlineData("transport_error", 0)]
    [InlineData("cancelled", 0)]
    [InlineData("missing_acknowledgement", 0)]
    [InlineData("missing_acknowledgement", 1)]
    public async Task UncertainDeliveryIsNeverRetriedAndReviewPreservesOutcome(string reason, int count)
    {
        using var channel = new Transport();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        channel.Send = async ct =>
        {
            if (reason == "transport_error") throw new IOException("private-transport-error");
            if (reason == "cancelled")
            {
                await cancelled.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }
            return count == 0 ? [] : ["private-ack", ""];
        };
        var bridge = new ChannelBridge(_host, "default", channel);
        var pending = bridge.HandleAsync(Event, cancelled.Token);
        if (reason == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else if (reason == "transport_error") await Assert.ThrowsAsync<IOException>(() => pending);
        else await pending;
        var uncertain = Assert.Single(_host.DeliveryReceipts("default", "telegram", true));
        Assert.Equal(DeliveryState.Uncertain, uncertain.State);
        Assert.Equal(reason, uncertain.Reason);
        Assert.Equal(count, uncertain.AcknowledgementCount);
        Assert.NotNull(uncertain.FinishedAt);
        Assert.True(uncertain.NeedsReview);
        Assert.DoesNotContain("private-", _host.Store.Setting(ReceiptKey(uncertain))!);
        await bridge.HandleAsync(Event, Token);

        await using var observer = new PawHost(_root.FullName, _loop);
        var reviewed = observer.ResolveDeliveryReceipt("default", uncertain.Id, "  Checked the remote conversation. \n");
        Assert.Equal("Checked the remote conversation.", reviewed.ResolutionNote);
        Assert.NotNull(reviewed.ResolvedAt);
        Assert.False(reviewed.NeedsReview);
        Assert.Equal(uncertain, reviewed with { ResolutionNote = null, ResolvedAt = null });
        Assert.Empty(_host.DeliveryReceipts("default", unresolvedOnly: true));
        Assert.Equal(reviewed, _host.GetDeliveryReceipt("default", uncertain.Id));
        await new ChannelBridge(observer, "default", channel).HandleAsync(Event, Token);
        Assert.Equal(1, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("detail")]
    [InlineData("resolve")]
    public async Task AbandonedClaimBecomesUncertainWithoutAnotherSend(string inspect)
    {
        using var channel = new Transport();
        string? atSend = null;
        channel.Send = _ =>
        {
            var sending = Assert.Single(_host.DeliveryReceipts("default"));
            atSend = _host.Store.Setting(ReceiptKey(sending));
            return Task.FromResult<IReadOnlyList<string>>(["private-ack"]);
        };
        await new ChannelBridge(_host, "default", channel).HandleAsync(Event, Token);
        var confirmed = Assert.Single(_host.DeliveryReceipts("default"));
        Assert.NotNull(atSend);
        // Replay the exact durable state from before the absent process received its acknowledgement.
        _host.Store.SetSetting(ReceiptKey(confirmed), atSend);
        await using var reopened = new PawHost(_root.FullName, _loop);
        var restored = inspect switch
        {
            "list" => Assert.Single(reopened.DeliveryReceipts("default", unresolvedOnly: true)),
            "detail" => reopened.GetDeliveryReceipt("default", confirmed.Id),
            _ => reopened.ResolveDeliveryReceipt("default", confirmed.Id, "Manually verified")
        };
        Assert.NotNull(restored);
        Assert.Equal(DeliveryState.Uncertain, restored.State);
        Assert.Equal("interrupted", restored.Reason);
        Assert.NotNull(restored.FinishedAt);
        Assert.Equal(0, restored.AcknowledgementCount);
        Assert.Equal(inspect != "resolve", restored.NeedsReview);
        Assert.Equal(restored, _host.GetDeliveryReceipt("default", confirmed.Id));
        await new ChannelBridge(reopened, "default", channel).HandleAsync(Event, Token);
        Assert.Equal(1, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
    }

    [Fact]
    public async Task SilentReplyCreatesACompletedFenceWithoutSending()
    {
        using var channel = new Transport();
        _loop.Reply = "⟦ hidden headline ⟧";
        var bridge = new ChannelBridge(_host, "default", channel);
        await bridge.HandleAsync(Event, Token);
        await bridge.HandleAsync(Event, Token);
        var receipt = Assert.Single(_host.DeliveryReceipts("default"));
        Assert.Equal(DeliveryState.NoReply, receipt.State);
        Assert.NotNull(receipt.FinishedAt);
        Assert.False(receipt.NeedsReview);
        Assert.Equal(0, channel.Attempts);
        Assert.Equal(1, _loop.Turns);
    }

    private sealed class ReplyLoop : IAgentLoop
    {
        public int Turns;
        public string Reply { get; set; } = "private-response";
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Pause { get; set; }

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Turns);
            Entered.TrySetResult();
            if (Pause != null) await Pause.Task.WaitAsync(cancellationToken);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, Reply));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([provider.Model]);
    }

    private sealed class Transport(string name = "telegram") : ITextChannel
    {
        public string Name => name;
        public int Attempts;
        public Func<CancellationToken, Task<IReadOnlyList<string>>> Send { get; set; }
            = _ => Task.FromResult<IReadOnlyList<string>>(["private-ack"]);

        public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Attempts);
            return Send(cancellationToken);
        }

        public void Dispose() { }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }
}
