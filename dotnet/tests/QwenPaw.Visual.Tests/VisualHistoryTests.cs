using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Visual.Tests;

public sealed partial class VisualTests
{
    private static readonly VisualCompactOptions Enabled = new(Enabled: true, Effort: VisualEffort.Medium);
    private static readonly string Dense = string.Concat(Enumerable.Repeat(
        "ITEM-421 costs $12.30. Contact review@example.test with sampleId=84291 and --dry-run. ", 360));

    private static ChatMessage[] History() =>
    [
        new(Role.System, "Persistent instructions"),
        new ChatMessage(Role.User, "Scroll's native memory") { ContextTag = "scroll_memory" },
        new(Role.User, Dense),
        new(Role.Assistant, "First response", [new("call-a", "lookup", "{\"key\":\"original\"}"),
            new("call-b", "inspect", "{}")], Reasoning: "private-old-reasoning"),
        new(Role.Tool, "A stored answer", ToolCallId: "call-b", ToolName: "inspect"),
        new(Role.Tool, "Another result", ToolCallId: "call-a", ToolName: "lookup"),
        new(Role.Assistant, "A complete old turn"),
        new(Role.User, "Recent request"),
        new(Role.Assistant, "Recent answer", Reasoning: "native recent thinking"),
        new(Role.User, "Current request")
    ];

    [Theory]
    [InlineData(VisualEffort.Low)]
    [InlineData(VisualEffort.Medium)]
    [InlineData(VisualEffort.High)]
    public async Task CompactionPreservesNativeBoundariesAndMeasuresCosts(VisualEffort effort)
    {
        var service = await VerifiedAsync();
        var history = History();
        string original = JsonSerializer.Serialize(history);
        var result = await service.PrepareAsync(Provider, history, Enabled with { Effort = effort }, Token);
        var receipt = result.Receipt;
        Assert.True(receipt.Applied, receipt.Reason);
        Assert.Equal(5, receipt.MessageCount);
        Assert.Equal(1, receipt.TurnCount);
        Assert.Equal(2, receipt.Start);
        Assert.Equal(original, JsonSerializer.Serialize(history));
        Assert.Same(history[0], result.Messages[0]);
        Assert.Same(history[1], result.Messages[1]);
        Assert.Equal(history[^3..], result.Messages.TakeLast(3).ToArray());
        var visual = result.Messages[2];
        Assert.Equal("visual_history", visual.ContextTag);
        Assert.Equal(Role.User, visual.Role);
        Assert.Contains("ITEM-421", visual.Text);
        Assert.Contains("review@example.test", visual.Text);
        Assert.Contains("--dry-run", visual.Text);
        Assert.DoesNotContain("private-old-reasoning", visual.Text);
        Assert.NotEmpty(visual.Attachments!);
        Assert.Equal(receipt.ImageCount, visual.Attachments!.Length);
        var pages = visual.Attachments.Select(a => PngFixture.Decode(Convert.FromBase64String(a.DataBase64))).ToArray();
        int patches = pages.Sum(p => ((p.Width + 27) / 28) * ((p.Height + 27) / 28));
        Assert.Equal((patches * 11 + 9) / 10, receipt.ImageTokens);
        var counter = QwenTokenCounter.Instance;
        Assert.Equal(history[2..7].Sum(m => counter.Count(m with { Reasoning = null })), receipt.SourceTokens);
        Assert.Equal(counter.Count(visual with { Attachments = null }), receipt.TextTokens);
        Assert.Equal(receipt.SourceTokens - receipt.TextTokens - receipt.ImageTokens, receipt.SavedTokens);
        Assert.True(receipt.SavingsRatio > .10);
        Assert.Contains(pages[0].Rgb.Chunk(3), rgb => rgb[1] > rgb[0] && rgb[1] > rgb[2]);
        Assert.Contains(pages[^1].Rgb.Chunk(3), rgb => rgb[2] > rgb[0] && rgb[2] > rgb[1]);
        Assert.DoesNotContain(result.Messages, m => m.ToolCalls != null || m.Role == Role.Tool);
    }

    [Fact]
    public async Task RecallReadsOnlyCollapsedSourceDataAndToolPairs()
    {
        var service = await VerifiedAsync();
        var history = History();
        var result = await service.PrepareAsync(Provider, history, Enabled, Token);
        var recall = Assert.IsType<VisualRecall>(result.Recall);
        var call = Assert.Single(recall.Find("original", cancellationToken: Token));
        Assert.Equal(history[3].Id, call.MessageId);
        Assert.Contains("name=lookup", call.Text);
        var tool = Assert.Single(recall.Find("stored answer", cancellationToken: Token));
        Assert.Equal(history[4].Id, tool.MessageId);
        Assert.Equal(Role.Tool, tool.Role);
        Assert.Empty(recall.Find("Current request", cancellationToken: Token));
        Assert.Empty(recall.Find("private-old-reasoning", cancellationToken: Token));
        Assert.Empty(recall.Find("native memory", cancellationToken: Token));
        Assert.Equal(2, recall.Find("costs", 2, Token).Count);
        var matching = await recall.ExecuteAsync(new ToolCall("recall-1", VisualRecall.Definition.Name,
            "{\"query\":\"stored answer\"}"), Token);
        Assert.False(matching.IsError);
        Assert.Contains(history[4].Id, matching.Text);
        Assert.Equal("recall-1", matching.ToolCallId);
        var invalid = await recall.ExecuteAsync(new ToolCall("recall-2", VisualRecall.Definition.Name,
            "{\"query\":\"stored answer\",\"limit\":500}"), Token);
        Assert.True(invalid.IsError);
    }

    [Fact]
    public async Task ExistingImagesAreUntouchedAndConsumeThePageAllowance()
    {
        var service = await VerifiedAsync();
        var history = History();
        var native = new Attachment("original.png", "image/png", "AA==");
        history[^1] = history[^1] with { Attachments = [native] };
        var limit = await service.PrepareAsync(Provider, history, Enabled with { MaxImages = 1 }, Token);
        Assert.False(limit.Receipt.Applied);
        Assert.Equal("image_limit", limit.Receipt.Reason);
        Assert.Same(history[^1], limit.Messages[^1]);
        var allowed = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.True(allowed.Receipt.Applied);
        Assert.Same(native, Assert.Single(allowed.Messages[^1].Attachments!));
        Assert.Equal(allowed.Receipt.ImageCount + 1, allowed.Messages.Sum(x => x.Attachments?.Length ?? 0));
        history[3] = history[3] with { Attachments = [native] };
        var protectedTurn = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.False(protectedTurn.Receipt.Applied);
        Assert.Equal(history, protectedTurn.Messages);
    }

    [Fact]
    public async Task EmptySparseAndIncompressiblePrefixesAreNeverRendered()
    {
        var service = await VerifiedAsync();
        var history = History();
        history[2] = history[2] with { Text = "short" };
        var sparse = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.False(sparse.Receipt.Applied);
        Assert.Equal(history, sparse.Messages);
        history[2] = history[2] with { Text = new string(' ', 30_000) };
        var repetition = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.False(repetition.Receipt.Applied);
        Assert.Equal(0, repetition.Receipt.SavedTokens);
        var empty = await service.PrepareAsync(Provider, [], Enabled, Token);
        Assert.Empty(empty.Messages);
        Assert.Equal("recent_turns", empty.Receipt.Reason);
    }
}
