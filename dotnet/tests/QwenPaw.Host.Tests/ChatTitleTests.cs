using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed class ChatTitleTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-title-");
    private readonly Script _script = new();
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ChatTitleTests() => _host = new(_root.FullName, _script);

    [Fact]
    public async Task ExtraRequestIsOffUntilEnabledAndNeverAppliesRetroactively()
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        var first = await Send(chat, "First message");
        Assert.False(_host.ChatTitles("default").Enabled);
        Assert.Equal("First message", _host.Chat(chat.Id).Name);
        _host.SetChatTitles("default", new(true, 23.5));
        await Send(chat, "Second message");
        await Send(_host.CreateChat("default", "A custom name"), "Another message");
        Assert.Equal("First message", _host.Chat(chat.Id).Name);
        Assert.False(_script.Started.Task.IsCompleted);
        Assert.Equal(3, _script.MainCalls);
        Assert.Equal(3, _host.Store.Runs().Count);
        Assert.Equal(RunState.Completed, _host.Store.GetRun(first.Id)!.State);
    }

    [Fact]
    public async Task BackgroundTitleUsesTheSelectedModelAndOnlyAnExcerptOfTheFirstUserMessage()
    {
        _host.SetChatTitles("default", new(true));
        var chat = _host.CreateChat("default", providerId: "codex");
        chat = _host.Runtime.SetChatReasoning(chat, _host.Provider("codex"), "medium");
        string input = "Rail trip " + new string('s', 489) + "🦉Private suffix";
        var changed = new List<string>();
        _host.ChatTitleChanged += (agent, id) => changed.Add(agent + "/" + id);
        var run = await Send(chat, input);
        var request = await _script.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        var pending = _host.WaitForChatTitleAsync(run.Id, Token);
        Assert.False(pending.IsCompleted);
        Assert.Empty(_host.Runtime.Active);
        Assert.Equal("codex", request.Provider.Id);
        Assert.Equal("medium", request.Provider.ReasoningEffort);
        Assert.Equal(256, request.Provider.MaxTokens);
        Assert.Null(request.Fallback);
        Assert.Equal("default", request.AgentId);
        Assert.Equal(1, request.MaxSteps);
        Assert.Empty(request.Tools);
        Assert.Equal([Role.System, Role.User], request.History.Select(m => m.Role));
        Assert.Contains("six words", request.History[0].Text);
        Assert.Equal(input[..499], request.History[1].Text);
        Assert.Null(request.History[1].Attachments);
        Assert.DoesNotContain("Private suffix", request.History[1].Text);
        Assert.DoesNotContain("Reply", request.History[1].Text);
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
        _host.Store.UpdateChatDetails(chat, pinned: true);
        _script.Release.SetResult("<think>private</think>\n“Summer Rail Trip!”\nIgnored");
        await pending;
        var saved = _host.Chat(chat.Id);
        Assert.Equal("Summer Rail Trip", saved.Name);
        Assert.Equal(new[] { "default/" + chat.Id }, changed);
        Assert.True(saved.Pinned);
        Assert.Equal("medium", ChatReasoning.Preference(saved, _host.Provider("codex")));
        var record = Assert.Single(_host.Store.Runs(chat.Id), item => item.Id != run.Id);
        Assert.Equal("title", Assert.Single(record.UsageSlices!).Purpose);
        Assert.Equal(new TokenUsage(12, 4), record.Usage);
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
        Assert.Equal(input, _host.Store.History(chat.Id)[0].Text);
        await Send(saved, "One more");
        Assert.Equal(1, _script.Titles);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("clear")]
    [InlineData("provider")]
    [InlineData("disable")]
    [InlineData("disable-and-enable")]
    public async Task PendingTitleCannotOverwriteAnOwnerChangeOrResurrectDeletedData(string change)
    {
        _host.SetChatTitles("default", new(true));
        var chat = _host.CreateChat("default", providerId: "codex");
        var run = await Send(chat, "Placeholder name");
        await _script.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        using var other = new PawStore(_root.FullName);
        var saved = other.GetChat(chat.Id)!;
        switch (change)
        {
            case "rename": other.UpdateChatDetails(saved, name: "Manual title"); break;
            case "archive": other.SaveChat(saved with { Archived = true }); break;
            case "delete": other.DeleteChat(chat.Id); break;
            case "clear": other.ReplaceHistory(chat.Id, []); break;
            case "provider": other.SetChatProvider(saved, null); break;
            case "disable": _host.SetChatTitles("default", new(false)); break;
            case "disable-and-enable":
                _host.SetChatTitles("default", new(false));
                _host.SetChatTitles("default", new(true));
                break;
        }
        var expected = other.GetChat(chat.Id);
        _script.Release.SetResult("A generated title");
        await _host.WaitForChatTitleAsync(run.Id, Token);
        Assert.Equal(expected, other.GetChat(chat.Id));
        if (change == "delete") Assert.Empty(other.Runs(chat.Id));
        if (change == "rename") Assert.Equal("Manual title", expected!.Name);
        if (change == "clear") Assert.Empty(other.History(chat.Id));
    }

    [Fact]
    public async Task TimeoutCancelsOnlyTheTitleOperationAndKeepsTheSuccessfulReply()
    {
        _host.SetChatTitles("default", new(true, 1));
        var chat = _host.CreateChat("default", providerId: "codex");
        var run = await Send(chat, "An opening text");
        await _script.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await _host.WaitForChatTitleAsync(run.Id, Token);
        Assert.True(_script.Cancelled);
        Assert.Equal("An opening text", _host.Chat(chat.Id).Name);
        Assert.Equal("Reply", _host.Store.History(chat.Id).Last().Text);
        Assert.Equal(RunState.Completed, Assert.Single(_host.Store.Runs(chat.Id)).State);
    }

    [Fact]
    public async Task UnavailableTitleModelAndMalformedSettingsLeaveTheTurnIntact()
    {
        _host.Store.SetSetting("auto-title:default", "{");
        var first = _host.CreateChat("default", providerId: "codex");
        await Send(first, "Malformed");
        Assert.False(_script.Started.Task.IsCompleted);
        _host.SetChatTitles("default", new(true));
        var second = _host.CreateChat("default", providerId: "codex");
        var run = await Send(second, "My clean prompt");
        await _script.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        _script.Release.SetException(new IOException("Offline fixture"));
        await _host.WaitForChatTitleAsync(run.Id, Token);
        Assert.Equal("My clean prompt", _host.Chat(second.Id).Name);
        Assert.Equal(2, _host.Store.History(second.Id).Count);
        Assert.Equal(RunState.Completed, _host.Store.GetRun(run.Id)!.State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(.99)]
    [InlineData(601)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void InvalidLimitsLeaveThePreviousPreferenceIntact(double timeout)
    {
        _host.SetChatTitles("default", new(true, 31.5));
        Assert.Throws<ArgumentException>(() => _host.SetChatTitles("default", new(true, timeout)));
        Assert.Equal(new ChatTitleOptions(true, 31.5), _host.ChatTitles("default"));
    }

    [Theory]
    [InlineData("  \"A new title!\"\nNo second line", "A new title")]
    [InlineData("  <think a=\"1\">noise</think > <reasoning>secret</reasoning> 标题。", "标题")]
    [InlineData("<analysis>never showed an answer", "")]
    [InlineData("<think>inside</analysis>leak", "")]
    [InlineData("<think>before<think>inner</think>inside</think>title", "")]
    [InlineData("<think>inside</think bad>title", "")]
    [InlineData("Visible <analysis>hidden</analysis>", "")]
    [InlineData("Visible <think", "")]
    [InlineData("Reasoning text</think>\nTitle", "")]
    [InlineData("<Thinking>private</THINKING>\nAn exhibit of maps", "An exhibit of maps")]
    [InlineData("First\u2028Second", "First")]
    [InlineData("Title\u202EText", "")]
    [InlineData("Title\u001B[31m", "")]
    [InlineData(" \n ", "")]
    public void CleanerUsesOnlyAVerifiedFirstVisibleLine(string text, string expected) =>
        Assert.Equal(expected, PawHost.CleanTitle(text));

    private async Task<RunInfo> Send(ChatSpec chat, string input)
    {
        var run = _host.StartTurn(chat.Id, input, options: new RunOptions(EnableTools: false, IncludeWorkspace: false));
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(RunState.Completed, result.State);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class Script : IAgentLoop
    {
        public int MainCalls { get; private set; }
        public int Titles { get; private set; }
        public bool Cancelled { get; private set; }
        public TaskCompletionSource<TurnRequest> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (request.History[0].Role == Role.System && request.History[0].Text.StartsWith("Write a short conversation title"))
            {
                Titles++;
                Started.TrySetResult(request);
                string title;
                try { title = await Release.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { Cancelled = true; throw; }
                yield return new(TurnEventKind.Usage, Usage: new(12, 4));
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, title));
            }
            else
            {
                MainCalls++;
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "Reply"));
            }
        }
    }
}
