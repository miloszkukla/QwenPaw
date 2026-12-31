using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Visual.Tests;

public sealed partial class VisualTests
{
    private sealed class FixedCounter : ITokenCounter
    {
        public int PromptCost { get; set; }
        public int Count(string text) => 2000;
        public int Count(ChatMessage message) => message.ContextTag == "visual_history" ? PromptCost : 2000;
    }

    [Fact]
    public async Task ExactlyTenPercentSavingKeepsNativeHistory()
    {
        var counter = new FixedCounter();
        var service = new VisualCompactService(counter);
        Assert.True(await service.ProbeAsync(Provider, ReadImage, Token));
        var input = History();
        var initial = await service.PrepareAsync(Provider, input, Enabled, Token);
        Assert.True(initial.Receipt.Applied);
        Assert.Equal(10_000, initial.Receipt.SourceTokens);
        counter.PromptCost = 9_000 - initial.Receipt.ImageTokens;
        var equal = await service.PrepareAsync(Provider, input, Enabled, Token);
        Assert.False(equal.Receipt.Applied);
        Assert.Equal(input, equal.Messages);
        counter.PromptCost--;
        var better = await service.PrepareAsync(Provider, input, Enabled, Token);
        Assert.True(better.Receipt.Applied);
        Assert.Equal(1001, better.Receipt.SavedTokens);
    }

    [Fact]
    public void PatchBudgetRoundsEachAxisAndAppliesOneMargin()
    {
        VisualPage[] pages = [new(28, 28, [], 0), new(29, 57, [], 0), new(1, 84, [], 0)];
        Assert.Equal(11, VisualCompactService.EstimateImageTokens(pages));
        Assert.Equal(0, VisualCompactService.EstimateImageTokens([]));
    }

    [Fact]
    public async Task MalformedProviderBlocksFallBackToOriginalHistory()
    {
        var service = await VerifiedAsync();
        var messages = History();
        messages[2] = messages[2] with { Attachments = [new("bad", "", "AA==")] };
        var malformed = await service.PrepareAsync(Provider, messages, Enabled, Token);
        Assert.Equal("unsupported_messages", malformed.Receipt.Reason);
        Assert.Equal(messages, malformed.Messages);
        messages[2] = messages[2] with { Attachments = null, ToolCalls = [null!] };
        var invalid = await service.PrepareAsync(Provider, messages, Enabled, Token);
        Assert.Equal("unsupported_messages", invalid.Receipt.Reason);
    }

    [Fact]
    public async Task PrefixSelectionHonorsTotalImagesAndCompleteTurnBoundaries()
    {
        var service = await VerifiedAsync();
        var first = History();
        ChatMessage[] history = [.. first[..7], new(Role.User, Dense), new(Role.Assistant, "Next answer"), .. first[7..]];
        var full = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.Equal(2, full.Receipt.TurnCount);
        var allowance = await service.PrepareAsync(Provider, first, Enabled, Token);
        var smaller = await service.PrepareAsync(Provider, history, Enabled with { MaxImages = allowance.Receipt.ImageCount }, Token);
        Assert.Equal(1, smaller.Receipt.TurnCount);
        Assert.Equal(first[2].Id, Assert.Single(smaller.Recall!.Find("ITEM-421", 1, Token)).MessageId);
        Assert.Same(history[7], smaller.Messages[3]);
        Assert.Equal(allowance.Receipt.ImageCount, smaller.Receipt.ImageCount);
    }

    [Fact]
    public async Task FactsRetainAbsolutePathsAndRepeatedIdentifiers()
    {
        var service = await VerifiedAsync();
        var history = History();
        history[2] = history[2] with { Text = "/proj-001/docs.md mentioned twice /proj-001/docs.md " + Dense };
        var transformed = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.Contains("/proj-001/docs.md (×2)", transformed.Messages[2].Text);
    }
}
