using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class FollowUpTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-follow-up-");
    private readonly ChatSpec _chat = ChatSpec.Create("main", "Queue test");
    private readonly PawStore _store;
    private readonly AgentProfile _agent = new("main", "Main", "Test instruction.", "primary", ShellEnabled: true,
        DisabledTools: ["other"], FallbackProviderId: "backup");
    private readonly ProviderProfile _primary = new("primary", "Primary", ProviderKind.OpenAI, "https://primary.invalid",
        "model-a", ReasoningEffort: "medium", Stop: ["stop"]);
    private readonly ProviderProfile _backup = new("backup", "Backup", ProviderKind.OpenAI, "https://backup.invalid",
        "model-b", ReasoningEffort: "low");
    private readonly ProviderProfile _summary = new("summary", "Summary", ProviderKind.OpenAI, "https://summary.invalid",
        "model-c");
    private readonly Loop _loop = new();
    private readonly Workspace _workspace = new();
    private readonly PawRuntime _runtime;
    private int _extensions, _memories, _completed, _decisions;

    public FollowUpTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(_primary);
        _store.SaveProvider(_backup);
        _store.SaveProvider(_summary);
        _store.SaveAgent(_agent);
        _store.SaveChat(_chat);
        _runtime = new(_root.FullName, _store, _loop, _ => _workspace, (_, _) =>
        {
            _extensions++;
            return Task.FromResult<IReadOnlyList<ToolBinding>>([External()]);
        })
        {
            OpenTurnMemory = (_, _) => { _memories++; return null; },
            CreateDecisionClient = _ => { _decisions++; return null; },
            AfterTurn = (_, _) => { _completed++; return Task.CompletedTask; }
        };
    }

    private static ToolBinding External() => new(new("external", "Fixture", "{}"),
        (_, _) => Task.FromResult(new ChatMessage(Role.Tool, "external result")));

    private async Task<LiveRun> Completed(RunOptions? options = null, string prompt = "first", string? chatId = null)
    {
        var run = _runtime.Start(chatId ?? _chat.Id, prompt, options: options);
        var info = await run.Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, info.State);
        return run;
    }

    private void Rejected(LiveRun previous, PawRuntime? runtime = null)
    {
        int runs = _store.Runs().Count, messages = _store.History(_chat.Id).Count;
        int requests = _loop.Requests.Count;
        Assert.ThrowsAny<InvalidOperationException>(() => (runtime ?? _runtime).StartFollowUp(previous, "queued"));
        Assert.Equal(runs, _store.Runs().Count);
        Assert.Equal(messages, _store.History(_chat.Id).Count);
        Assert.Equal(requests, _loop.Requests.Count);
    }

    private sealed class Workspace : IWorkspace
    {
        public string Root => "";
        public IReadOnlyList<ToolDefinition> Tools { get; } =
        [
            new("read_file", "Read", "{}"),
            new("write_file", "Write", "{}", true),
            new("execute_shell_command", "Fake foreground operation", "{}", true),
            new("read_skill", "Read a skill", "{}")
        ];
        public int Builds, Invocations;
        public bool Error;
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default)
        {
            Builds++;
            return Task.FromResult("WORKSPACE_SENTINEL");
        }
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default)
        {
            Invocations++;
            return Task.FromResult(new ChatMessage(Role.Tool, "synthetic tool output", IsError: Error));
        }
    }

    private sealed class Loop : IAgentLoop
    {
        public readonly List<TurnRequest> Requests = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Hold;
        public string? Invoke;
        public string Reply = "answer";

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No discovery in a chat.");

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Started.TrySetResult();
            if (Hold != null) await Hold.Task.WaitAsync(cancellationToken);
            if (Invoke is { } name)
            {
                var call = new ToolCall(Guid.NewGuid().ToString("N"), name, "{}");
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                var result = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: result);
            }
            if (Reply == "fail") throw new InvalidOperationException("synthetic failure");
            if (Reply == "empty") yield break;
            var active = Reply switch
            {
                "primary" => request.Provider with { Stop = ["stop"] },
                "fallback" => request.Fallback,
                "effort" => request.Provider with { ReasoningEffort = "high" },
                "other" => request.Provider with { Id = "unexpected" },
                _ => null
            };
            yield return new(TurnEventKind.Usage, Usage: new(10, 4), ActiveProvider: active);
            if (Reply == "partial")
            {
                yield return new(TurnEventKind.Text, "interrupted");
                yield break;
            }
            yield return new(TurnEventKind.Message, Message: Reply switch
            {
                "blank" => new(Role.Assistant, " "),
                "error" => new(Role.Assistant, "failed", IsError: true),
                "call" => new(Role.Assistant, "unresolved", [new("last", "read_file", "{}")]),
                "user" => new(Role.User, "more"),
                _ => new(Role.Assistant, "Fixture answer.")
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
