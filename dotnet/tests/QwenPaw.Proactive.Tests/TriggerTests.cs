using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Proactive.Tests;

public sealed class TriggerTests : TestProfile
{
    [Fact]
    public async Task OptInAndLatestUserTurnBothHaveToBeIdle()
    {
        var before = Clock.GetUtcNow();
        Add("Review a draft");
        Clock.Advance(120);
        Assert.False(Service.Status("main", Chat.Id).Enabled);
        Assert.Equal(0, await Service.TickAsync(cancellationToken: Token));
        var configured = Service.Configure("main", Chat.Id, true);
        Assert.Equal(30, configured.IdleMinutes);
        Assert.Equal(before, configured.LastUserAt);
        Assert.Equal(Clock.GetUtcNow().AddMinutes(30), configured.DueAt);
        Clock.Advance(29);
        Add("Please include the figures");
        Clock.Advance(29);
        Add("Here are the first two", Role.Assistant);
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Clock.Advance(1);
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
        var status = Service.Status("main", Chat.Id);
        Assert.Null(status.DueAt);
        Assert.False(status.Running);
        Assert.Equal(Clock.GetUtcNow(), status.LastSentAt);
        Assert.Equal(3, Store.History(Chat.Id).Count);
        Assert.Empty(Store.Runs());
        Assert.Equal(Chat.Id, Assert.Single(Delivered).ChatId);
        using var reopened = new PawStore(Root);
        var another = Open(reopened);
        Clock.Advance(300);
        Add("A later tool returned", Role.Tool);
        Assert.Equal(0, await another.TickAsync(cancellationToken: Token));
        Assert.Single(Prompts);
        Assert.Single(Delivered);
    }

    [Fact]
    public async Task NoUserOrAnUnansweredUpstreamSuggestionStaysQuiet()
    {
        Add("Plan", Role.System);
        Add("Unrequested draft", Role.Assistant);
        Add("Private tool output", Role.Tool);
        var status = Service.Configure("main", Chat.Id, true, 1);
        Assert.Null(status.LastUserAt);
        Clock.Advance(1);
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Add("Plan an event");
        Add("[PROACTIVE] Need a checklist?", Role.Assistant);
        Clock.Advance(1);
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Assert.Empty(Prompts);
        Add("Yes");
        Clock.Advance(1);
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1441)]
    public void RejectsInvalidIntervals(int minutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Service.Configure("main", Chat.Id, true, minutes));
        Assert.False(Service.Status("main", Chat.Id).Enabled);
    }

    [Fact]
    public async Task OnlyAnExplicitlySelectedLocalChatCanBeRead()
    {
        Ready();
        var secondary = ChatSpec.Create("other");
        Store.SaveChat(secondary);
        Add("Other agent's plans", chat: secondary);
        foreach (var chat in new[]
        {
            ChatSpec.Create("main", channel: "telegram"),
            ChatSpec.Create("main", userId: "visitor"),
            ChatSpec.Create("main", source: "subagent"),
            ChatSpec.Create("main", source: "loop"),
            ChatSpec.Create("main") with { Archived = true },
            secondary
        })
        {
            Store.SaveChat(chat);
            Assert.Throws<InvalidOperationException>(() => Service.Configure("main", chat.Id, true));
            Assert.False(Service.Status("main", chat.Id).Enabled);
        }
        Assert.Equal(0, Service.Clear("other", Chat.Id));
        Assert.False(Service.Cancel("other", Chat.Id));
        Assert.False(Service.Status("other", Chat.Id).Enabled);
        Assert.Equal(0, await Service.TickAsync("other", Token));
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
        Assert.DoesNotContain("Other agent", Assert.Single(Prompts).UserPrompt);
    }

    [Theory]
    [InlineData(RunState.Running)]
    [InlineData(RunState.WaitingForApproval)]
    public async Task AnActiveRunDefersGeneration(RunState state)
    {
        Ready();
        var run = new RunInfo("run", Chat.Id, "p", "fake", RunState.Running, Clock.GetUtcNow());
        Store.SaveRun(run);
        if (state != RunState.Running) Store.SaveRun(run with { State = state });
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Assert.Empty(Prompts);
        Store.SaveRun(run with { State = RunState.Completed, EndedAt = Clock.GetUtcNow() });
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
    }

    [Fact]
    public async Task DeleteRecreateAndArchiveCannotInheritOptIn()
    {
        Ready();
        Store.DeleteChat(Chat.Id);
        var status = Service.Status("main", Chat.Id);
        Assert.False(status.Enabled);
        Assert.False(status.Running);
        Assert.Null(status.LastUserAt);
        Store.SaveChat(Chat);
        Assert.False(Service.Status("main", Chat.Id).Enabled);
        Ready();
        Store.DeleteChat(Chat.Id);
        Store.SaveChat(ChatSpec.Create("main") with { Id = Chat.Id });
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Assert.False(Service.Status("main", Chat.Id).Enabled);
        Service.Configure("main", Chat.Id, true);
        Store.SaveChat(Store.GetChat(Chat.Id)! with { Archived = true });
        Assert.False(Service.Status("main", Chat.Id).Enabled);
        Assert.Null(Store.Setting("proactive:v1"));
    }

    [Fact]
    public void ClearSupportsChatAgentAndWholeProfile()
    {
        var a = ChatSpec.Create("main");
        var b = ChatSpec.Create("other");
        Store.SaveChat(a);
        Store.SaveChat(b);
        foreach (var chat in new[] { Chat, a, b }) Service.Configure(chat.AgentId, chat.Id, true);
        Store.DeleteChat(Chat.Id);
        Assert.Equal(1, Service.Clear("main", Chat.Id));
        Assert.True(Service.Status(a.AgentId, a.Id).Enabled);
        Assert.Equal(1, Service.Clear("main"));
        Assert.True(Service.Status(b.AgentId, b.Id).Enabled);
        Assert.Equal(1, Service.Clear());
        Assert.Null(Store.Setting("proactive:v1"));
        Assert.Equal(0, Service.Clear());
    }
}
