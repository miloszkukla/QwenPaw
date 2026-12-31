using System.Text.Json.Nodes;
using QwenPaw.Storage;

namespace QwenPaw.Proactive.Tests;

public sealed class ConcurrencyTests : TestProfile
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task Wait(Task task) => task.WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task LiveClaimSurvivesAnotherHostAndCompletesOnlyOnce()
    {
        Ready();
        using var otherStore = new PawStore(Root);
        var entered = Signal();
        var release = Signal();
        var first = Open(generate: async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return "Here is a reminder";
        });
        var pending = first.CheckAsync("main", Chat.Id, Token);
        await Wait(entered.Task);
        var second = Open(otherStore);
        Assert.True(second.Status("main", Chat.Id).Running);
        Assert.False(await second.CheckAsync("main", Chat.Id, Token));
        release.SetResult();
        Assert.True(await pending);
        Assert.Single(Delivered);
        Assert.False(second.Status("main", Chat.Id).Running);
        Assert.False(await second.CheckAsync("main", Chat.Id, Token));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("delete")]
    [InlineData("reply")]
    public async Task RevocationCancelsAnInProgressGenerationBeforeDelivery(string action)
    {
        Ready();
        var entered = Signal();
        var stopped = Signal();
        using var otherStore = new PawStore(Root);
        var first = Open(generate: async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped.TrySetResult(); }
            return "stale";
        });
        var second = Open(otherStore);
        var pending = first.CheckAsync("main", Chat.Id, Token);
        await Wait(entered.Task);
        switch (action)
        {
            case "cancel": Assert.True(second.Cancel("main", Chat.Id)); break;
            case "disable": Assert.False(second.Configure("main", Chat.Id, false).Enabled); break;
            case "remove": Assert.Equal(1, second.Clear("main")); break;
            case "delete": otherStore.DeleteChat(Chat.Id); break;
            case "reply": Add("I finished the paper"); break;
        }
        await Wait(stopped.Task);
        Assert.False(await pending);
        Assert.Empty(Delivered);
        Assert.False(await second.CheckAsync("main", Chat.Id, Token));
        Assert.Equal(action is "cancel" or "reply", second.Status("main", Chat.Id).Enabled);
    }

    [Fact]
    public async Task ExternalCancellationReleasesClaimWithoutRecordingDelivery()
    {
        Ready();
        var entered = Signal();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = Open(generate: async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "stale";
        });
        var pending = first.CheckAsync("main", Chat.Id, stop.Token);
        await Wait(entered.Task);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(first.Status("main", Chat.Id).Running);
        Assert.Empty(Delivered);
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
    }

    [Fact]
    public async Task DeliveryRetryAfterUncertainCommitReusesExactIdentityAndPayload()
    {
        Ready();
        var inbox = new Dictionary<string, ProactiveSuggestion>();
        var callbacks = 0;
        Task Deliver(ProactiveSuggestion suggestion, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            callbacks++;
            if (inbox.TryAdd(suggestion.Id, suggestion)) throw new IOException("lost acknowledgement");
            Assert.Equal(inbox[suggestion.Id], suggestion);
            return Task.CompletedTask;
        }
        var first = Open(deliver: Deliver);
        await Assert.ThrowsAsync<IOException>(() => first.CheckAsync("main", Chat.Id, Token));
        using var reopened = new PawStore(Root);
        var second = Open(reopened, (_, _) => throw new InvalidOperationException("Must not regenerate."), Deliver);
        Assert.False(await second.CheckAsync("main", Chat.Id, Token));
        Clock.Advance(1);
        Assert.True(await second.CheckAsync("main", Chat.Id, Token));
        Assert.Equal(2, callbacks);
        Assert.Single(inbox);
        Assert.Single(Prompts);
        Assert.False(await second.CheckAsync("main", Chat.Id, Token));
    }

    [Fact]
    public async Task DeadProcessClaimIsRecoveredWithoutChangingTheOptIn()
    {
        Ready();
        const string key = "proactive:v1";
        var entries = JsonNode.Parse(Store.Setting(key)!)!;
        entries[Chat.Id]!["Runner"] = Guid.NewGuid().ToString("N");
        Store.SetSetting(key, entries.ToJsonString());
        using var reopened = new PawStore(Root);
        var service = Open(reopened);
        Assert.False(service.Status("main", Chat.Id).Running);
        Assert.True(await service.CheckAsync("main", Chat.Id, Token));
        Assert.Single(Delivered);
    }
}
