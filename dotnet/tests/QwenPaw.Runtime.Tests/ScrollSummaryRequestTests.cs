using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    private sealed class SummaryCapture : IAgentLoop, IWorkspace
    {
        public List<TurnRequest> Requests { get; } = [];
        public string Root => ".";
        public IReadOnlyList<ToolDefinition> Tools => [];

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) => Task.FromResult("");

        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No tools expected.");

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (request.RefreshContext is { } refresh) await refresh(false, cancellationToken);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, request.RefreshContext != null ? "Done" :
                "## Active Task\nPrior work\nStatus: completed\n## Current State\n- Verified" +
                "\n## Constraints\n(none)\n## Decisions\n(none)\n## Open Work\n(none)"));
        }
    }

    [Theory]
    [InlineData(true, "model", "medium")]
    [InlineData(false, "model", "medium")]
    [InlineData(true, "gpt-5.2", "none")]
    [InlineData(false, "gpt-5.2", "none")]
    public async Task ScrollUsesTheChatProfileAndDisablesReasoningForSummariesWhenSupported(bool manual,
        string model, string summaryEffort)
    {
        var selected = _provider with { Id = "chat", Model = model, ReasoningEffort = "high" };
        _store.SaveProvider(selected);
        var pinned = _store.SetChatProvider(_chat, selected);
        _store.SetChatReasoning(pinned, selected, "medium");
        Add(new(Role.User, "prior " + new string('1', 4000)));
        Add(new(Role.Assistant, "recorded"));
        var capture = new SummaryCapture();
        await using var runtime = new PawRuntime(_root.FullName, _store, capture, _ => capture);
        if (manual)
        {
            Add(new(Role.User, "next"));
            await runtime.CompactAsync(_chat.Id, cancellationToken: Token);
        }
        else
        {
            var run = runtime.Start(_chat.Id, "next", options: new(Interactive: false));
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            Assert.Equal("medium", Assert.Single(capture.Requests, r => r.RefreshContext != null).Provider.ReasoningEffort);
        }
        var summary = Assert.Single(capture.Requests, r => r.RefreshContext == null);
        Assert.Equal("chat", summary.Provider.Id);
        Assert.Equal(summaryEffort, summary.Provider.ReasoningEffort);
        Assert.Equal("high", _store.Providers().Single(p => p.Id == selected.Id).ReasoningEffort);
        Assert.Equal("medium", ChatReasoning.Preference(_store.GetChat(_chat.Id)!, selected));
    }

    [Theory]
    [InlineData(false, 2000, 4096, 500)]
    [InlineData(true, 2000, 4096, 500)]
    [InlineData(false, 2000, 300, 300)]
    [InlineData(true, 32768, 8192, 4000)]
    [InlineData(false, 2000, 4096, 500, "zh")]
    [InlineData(true, 2000, 4096, 500, "zh")]
    public async Task ActualSummaryRequestsReserveOutputWithoutMutatingEitherProvider(bool manual, int contextSize,
        int configured, int expected, string language = "en")
    {
        _store.SetSetting("persona:main", System.Text.Json.JsonSerializer.Serialize(new { language }));
        var summaryProvider = _provider with
        {
            Id = "summary",
            Model = "other",
            ContextSize = contextSize,
            MaxTokens = configured
        };
        _store.SaveProvider(summaryProvider);
        new ScrollOptions(SummaryProviderId: summaryProvider.Id).Save(_store, "main");
        Add(new(Role.User, "prior " + new string('1', 4000)));
        Add(new(Role.Assistant, "recorded"));
        var capture = new SummaryCapture();
        await using var runtime = new PawRuntime(_root.FullName, _store, capture, _ => capture);
        if (manual)
        {
            Add(new(Role.User, "next"));
            await runtime.CompactAsync(_chat.Id, cancellationToken: Token);
        }
        else
        {
            var run = runtime.Start(_chat.Id, "next", options: new(Interactive: false));
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            var active = Assert.Single(capture.Requests, r => r.RefreshContext != null);
            Assert.Equal(_provider.MaxTokens, active.Provider.MaxTokens);
        }
        var request = Assert.Single(capture.Requests, r => r.RefreshContext == null);
        Assert.Equal(summaryProvider.Id, request.Provider.Id);
        Assert.Equal(expected, request.Provider.MaxTokens);
        Assert.Empty(request.Tools);
        Assert.Equal([Role.System, Role.User], request.History.Select(m => m.Role));
        Assert.Contains(language == "zh" ? "使用中文" : "in English", request.History[0].Text);
        int input = request.History.Sum(m => QwenTokenCounter.Instance.Count(m));
        Assert.True(input + expected + Math.Clamp(contextSize / 50, 32, 1024) <= contextSize);
        Assert.Equal(configured, _store.Providers().Single(p => p.Id == summaryProvider.Id).MaxTokens);
    }
}
