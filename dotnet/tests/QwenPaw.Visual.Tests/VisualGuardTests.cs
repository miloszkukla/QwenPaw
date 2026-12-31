using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Visual.Tests;

public sealed partial class VisualTests
{
    [Fact]
    public async Task DisabledOrUnverifiedProvidersKeepNativeMessages()
    {
        var service = new VisualCompactService();
        var history = History();
        var disabled = await service.PrepareAsync(Provider, history, cancellationToken: Token);
        Assert.Equal("disabled", disabled.Receipt.Reason);
        Assert.Null(disabled.Recall);
        var unsupported = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.Equal("image_probe_required", unsupported.Receipt.Reason);
        Assert.False(unsupported.Receipt.Applied);
        Assert.Equal(history, unsupported.Messages);
        Assert.True(await service.ProbeAsync(Provider, ReadImage, Token));
        var stripped = await service.PrepareAsync(Provider, history, Enabled with { MediaStripped = true }, Token);
        Assert.Equal("media_stripped", stripped.Receipt.Reason);
        var fallback = await service.PrepareAsync(Provider with { Model = "other" }, history, Enabled, Token);
        Assert.Equal("image_probe_required", fallback.Receipt.Reason);
        var tight = await service.PrepareAsync(Provider, history, Enabled with { MaxImages = 1 }, Token);
        Assert.False(tight.Receipt.Applied);
        Assert.Equal(history, tight.Messages);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(65, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public async Task RefusesSettingsOutsideProtectionLimits(int pages, int recent)
    {
        var service = await VerifiedAsync();
        var history = History();
        var result = await service.PrepareAsync(Provider, history, Enabled with { MaxImages = pages, KeepRecentTurns = recent }, Token);
        Assert.Equal("unsupported_options", result.Receipt.Reason);
        Assert.Equal(history, result.Messages);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unpaired")]
    [InlineData("duplicate")]
    [InlineData("wrong_name")]
    [InlineData("nested")]
    [InlineData("cross_turn")]
    public async Task InvalidToolLifecycleNeverBecomesHistory(string fault)
    {
        var service = await VerifiedAsync();
        var history = History();
        switch (fault)
        {
            case "missing": history[5] = new(Role.Assistant, "Missing result"); break;
            case "unpaired": history[4] = history[4] with { ToolCallId = "unknown" }; break;
            case "duplicate": history[3] = history[3] with { ToolCalls = [new("same", "x", "{}"), new("same", "y", "{}")] }; break;
            case "wrong_name": history[4] = history[4] with { ToolName = "wrong" }; break;
            case "nested": history[4] = history[4] with { ToolCalls = [new("nested", "do", "{}")] }; break;
            case "cross_turn": (history[5], history[7]) = (history[7], history[5]); break;
        }
        var result = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.Equal("unsafe_tool_history", result.Receipt.Reason);
        Assert.Equal(history, result.Messages);
        Assert.Null(result.Recall);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("scroll_memory")]
    [InlineData("auto_continue")]
    [InlineData("task_notification")]
    [InlineData("loop_continuation")]
    [InlineData("rubric_evaluation")]
    [InlineData("request_only")]
    [InlineData("partial")]
    [InlineData("thought_signature")]
    [InlineData("visual_history")]
    public async Task ProtectedOrSyntheticHistoryStaysNative(string blocker)
    {
        var service = await VerifiedAsync();
        var history = History();
        var options = Enabled;
        if (blocker == "system") history[6] = new(Role.System, "Injected system instructions");
        else if (blocker == "partial") history[6] = history[6] with { IsPartial = true };
        else if (blocker == "request_only")
            options = Enabled with { ContextMessageIds = history.Where(m => m != history[6]).Select(m => m.Id).ToHashSet() };
        else if (blocker == "thought_signature")
            history[3].ToolCalls![0] = history[3].ToolCalls![0] with { ThoughtSignature = "protocol-bound" };
        else history[6] = new ChatMessage(Role.User, "Protected cue") { ContextTag = blocker };
        var result = await service.PrepareAsync(Provider, history, options, Token);
        Assert.False(result.Receipt.Applied);
        Assert.Equal(history, result.Messages);
    }

    [Fact]
    public async Task ExistingToolResultImagesInTheRecentTailRemainPaired()
    {
        var service = await VerifiedAsync();
        var prefix = History()[..7];
        var call = new ChatMessage(Role.Assistant, "", [new("tail", "preview", "{}")]);
        var attachment = new Attachment("preview.png", "image/png", "AA==");
        var resultMessage = new ChatMessage(Role.Tool, "Preview", ToolCallId: "tail", ToolName: "preview",
            Attachments: [attachment]);
        ChatMessage[] history = [.. prefix, new(Role.User, "Earlier"), call, resultMessage, new(Role.Assistant, "Review"),
            new(Role.User, "Current")];
        var result = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.True(result.Receipt.Applied);
        Assert.Same(call, result.Messages[^4]);
        Assert.Same(resultMessage, result.Messages[^3]);
        Assert.Same(attachment, Assert.Single(result.Messages[^3].Attachments!));
        var repeated = await service.PrepareAsync(Provider, result.Messages, Enabled, Token);
        Assert.Equal("already_compacted", repeated.Receipt.Reason);
        Assert.Equal(result.Messages, repeated.Messages);
    }

    [Fact]
    public async Task SmallerEligiblePrefixSurvivesLargeNativeMediaBoundary()
    {
        var service = await VerifiedAsync();
        var first = History()[..7];
        var native = new ChatMessage(Role.User, "Media request", Attachments: [new("clip.wav", "audio/wav", "AA==")]);
        ChatMessage[] history = [.. first, native, new(Role.Assistant, "Native reply"), .. History()[^3..]];
        var result = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.True(result.Receipt.Applied);
        Assert.Equal(1, result.Receipt.TurnCount);
        Assert.Same(native, result.Messages[3]);
        Assert.Equal(history[^5..], result.Messages.TakeLast(5));
        var recent = await service.PrepareAsync(Provider, History(), Enabled with { KeepRecentTurns = 3 }, Token);
        Assert.Equal("recent_turns", recent.Receipt.Reason);
    }

    private sealed class BrokenCounter : ITokenCounter
    {
        public int Count(string text) => throw new InvalidOperationException("Synthetic failure");
        public int Count(ChatMessage message) => throw new InvalidOperationException("Synthetic failure");
    }

    [Fact]
    public async Task CounterFailureFallsBackWhileCallerCancellationPropagates()
    {
        var service = new VisualCompactService(new BrokenCounter());
        Assert.True(await service.ProbeAsync(Provider, ReadImage, Token));
        var history = History();
        var result = await service.PrepareAsync(Provider, history, Enabled, Token);
        Assert.Equal("transform_failed", result.Receipt.Reason);
        Assert.Equal(history, result.Messages);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PrepareAsync(Provider, history, Enabled, cancel.Token));
    }
}
