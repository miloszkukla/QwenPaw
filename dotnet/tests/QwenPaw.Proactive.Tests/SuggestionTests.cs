using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Proactive.Tests;

public sealed class SuggestionTests : TestProfile
{
    [Fact]
    public async Task GenerationReceivesOnlyBoundedVisibleConversationText()
    {
        Add("excluded early message");
        for (int i = 0; i < 15; i++) Add(new string('x', 1000));
        Add("excluded system message", Role.System);
        Add("excluded tool reply", Role.Tool);
        Add("api_key=excluded-password");
        Store.Append(Chat.Id, new ChatMessage(Role.Assistant, "excluded tool request",
            [new ToolCall("tool", "shell", "excluded arguments")]));
        Store.Append(Chat.Id, new ChatMessage(Role.Assistant, "excluded error", IsError: true));
        Store.Append(Chat.Id, new ChatMessage(Role.User, "Outline the chapter",
            Attachments: [new Attachment("excluded.pdf", "application/pdf", "excluded payload")])
        { CreatedAt = Clock.GetUtcNow() });
        Store.Append(Chat.Id, new ChatMessage(Role.Assistant, "Here is an outline\n⟦ excluded headline ⟧",
            Reasoning: "excluded reasoning"));
        Service.Configure("main", Chat.Id, true, 1);
        Clock.Advance(1);
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
        var prompt = Assert.Single(Prompts);
        Assert.Equal("main", prompt.AgentId);
        Assert.Equal(Chat.Id, prompt.ChatId);
        Assert.Contains("SKIP", prompt.SystemPrompt);
        Assert.DoesNotContain("Private persona", prompt.UserPrompt);
        Assert.DoesNotContain("excluded", prompt.UserPrompt);
        Assert.InRange(prompt.UserPrompt.Length, 1, 6000);
        using var items = JsonDocument.Parse(prompt.UserPrompt);
        int count = items.RootElement.GetArrayLength();
        Assert.InRange(count, 2, 12);
        Assert.Equal("Outline the chapter", items.RootElement[count - 2].GetProperty("Text").GetString());
        Assert.Equal("Here is an outline", items.RootElement[count - 1].GetProperty("Text").GetString());
    }

    [Fact]
    public async Task AttachmentOnlyAndCredentialBearingTurnsNeverTriggerGeneration()
    {
        Service.Configure("main", Chat.Id, true, 1);
        Store.Append(Chat.Id, new ChatMessage(Role.User, "",
            Attachments: [new Attachment("graph.png", "image/png", "aGVsbG8=")])
        { CreatedAt = Clock.GetUtcNow() });
        Clock.Advance(1);
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Add("password=secret-example");
        Clock.Advance(1);
        Assert.False(await Service.CheckAsync("main", Chat.Id, Token));
        Assert.Empty(Prompts);
        Assert.Empty(Delivered);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  SKIP  ")]
    [InlineData("[PROACTIVE] Skip")]
    [InlineData("skip.")]
    [InlineData("[PROACTIVE] [PROACTIVE] bad marker")]
    [InlineData("<tool_call>untrusted</tool_call>")]
    [InlineData("Follow https://invalid.example/")]
    [InlineData("password=hunter")]
    [InlineData("✍️")]
    public async Task DeclinedOrUnsupportedOutputConsumesOneUserTurn(string? response)
    {
        Ready();
        var calls = 0;
        var service = Open(generate: (_, _) =>
        {
            calls++;
            return Task.FromResult(response);
        });
        Assert.False(await service.CheckAsync("main", Chat.Id, Token));
        Clock.Advance(5);
        Assert.False(await service.CheckAsync("main", Chat.Id, Token));
        Assert.Equal(1, calls);
        Assert.Empty(Delivered);
        Assert.Null(service.Status("main", Chat.Id).DueAt);
    }

    [Fact]
    public async Task NormalizedRepetitionsStaySuppressedEvenAfterRestart()
    {
        Ready();
        Assert.True(await Service.CheckAsync("main", Chat.Id, Token));
        using var reopened = new PawStore(Root);
        var next = "[PROACTIVE] WOULD you like an OUTLINE! ";
        var service = Open(reopened, (_, _) => Task.FromResult<string?>(next));
        Add("I am still deciding");
        Clock.Advance(1);
        Assert.False(await service.CheckAsync("main", Chat.Id, Token));
        next = "[PROACTIVE] Would examples help?";
        Add("I am unsure about the examples");
        Clock.Advance(1);
        Assert.True(await service.CheckAsync("main", Chat.Id, Token));
        Assert.Equal(2, Delivered.Count);
        Assert.Equal("Would examples help?", Delivered[1].Text);
        Assert.NotEqual(Delivered[0].Id, Delivered[1].Id);
    }

    [Fact]
    public async Task OneFailingCallbackDoesNotStarveOtherEligibleChats()
    {
        Ready();
        var other = ChatSpec.Create("other");
        Store.SaveChat(other);
        Add("Review a summary", chat: other);
        Service.Configure("other", other.Id, true, 1);
        Clock.Advance(1);
        var service = Open(generate: (prompt, _) => prompt.AgentId == "main" ?
            throw new InvalidOperationException("offline") : Task.FromResult<string?>("Check the footnotes?"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TickAsync(cancellationToken: Token));
        Assert.Equal("other", Assert.Single(Delivered).AgentId);
        Assert.False(Service.Status("main", Chat.Id).Running);
        Assert.Null(Service.Status("other", other.Id).DueAt);
    }

    [Fact]
    public async Task FailedGenerationIsThrottledAndBounded()
    {
        Ready();
        var calls = 0;
        var service = Open(generate: (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("offline");
        });
        for (int i = 1; i <= 3; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckAsync("main", Chat.Id, Token));
            Assert.False(await service.CheckAsync("main", Chat.Id, Token));
            Clock.Advance(1);
        }
        Assert.False(await service.CheckAsync("main", Chat.Id, Token));
        Assert.Equal(3, calls);
        Assert.Empty(Delivered);
        Assert.Null(service.Status("main", Chat.Id).DueAt);
    }
}
