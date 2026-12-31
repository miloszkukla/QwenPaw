using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Teams.Tests;

internal sealed class TeamProfile : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qwenpaw-teams-").FullName;

    internal TestHost Open() => new(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);
}

internal sealed class TestHost : IAsyncDisposable
{
    private readonly string _root;

    internal TestHost(string root)
    {
        _root = root;
        Store = new PawStore(root);
        if (Store.Agents().Count == 0)
        {
            Store.SaveProvider(new ProviderProfile("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
            Store.SaveAgent(new("main", "Coordinator", "Main agent", "test"));
            Store.SaveAgent(new("other", "Analyst", "Second agent", "test"));
            Store.SaveChat(ChatSpec.Create("main", sessionId: "owner-session"));
        }
        Caller = Store.Chats("main").Single(c => c.UserId == "local" && c.SessionId == "owner-session");
        Inbox = new InboxStore(root);
        Runtime = new PawRuntime(root, Store, new ScriptedLoop(this), a => Workspace(a.Id), Bind);
        Tasks = new BackgroundTasks(Inbox, Store, Runtime);
        Team = new TeamService(Store, Runtime, Tasks, Workspace);
    }

    internal PawStore Store { get; }
    internal InboxStore Inbox { get; }
    internal ChatSpec Caller { get; }
    internal string Id => Caller.Id;
    internal PawRuntime Runtime { get; }
    internal BackgroundTasks Tasks { get; }
    internal TeamService Team { get; }
    internal ConcurrentQueue<TurnRequest> Requests { get; } = new();
    internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal WorkspaceService Workspace(string id) => new(Path.Combine(_root, "workspace", id));
    internal CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<IReadOnlyList<ToolBinding>> Bind(ChatSpec caller, CancellationToken token) =>
        Task.FromResult(Team.Bind(caller));

    internal Task<ChatMessage> Call(string name, string json) =>
        Team.Bind(Caller).Single(b => b.Definition.Name == name).Execute(new ToolCall("test-call", name, json), Token);

    internal async Task Wait(Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (!done()) await Task.Delay(10, limit.Token);
    }

    internal async Task<TaskRecord> Finished(TaskRecord task)
    {
        var result = await Team.WaitAsync(Id, [task.TaskId], timeoutSeconds: 15, cancellationToken: Token);
        Assert.False(result.TimedOut);
        return Assert.Single(result.Tasks);
    }

    public async ValueTask DisposeAsync()
    {
        await Tasks.DisposeAsync();
        await Runtime.DisposeAsync();
        Inbox.Dispose();
        Store.Dispose();
    }

    private sealed class ScriptedLoop(TestHost app) : IAgentLoop
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["fake"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            app.Requests.Enqueue(request);
            var prompt = request.History.Last(m => m.Role == Role.User).Text;
            if (prompt.EndsWith("fail", StringComparison.Ordinal)) throw new InvalidOperationException("private provider error");

            if (prompt is "parent" or "try write")
            {
                var call = prompt == "parent"
                    ? new ToolCall("spawn", "spawn_subagent", """{"task":"child","allowed_tools":[]}""")
                    : new ToolCall("write", "write_file", """{"file_path":"output.md","content":"unexpected"}""");
                yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                var tool = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: tool);
            }
            if (prompt.EndsWith("hold", StringComparison.Ordinal))
            {
                yield return new(TurnEventKind.Reasoning, Text: "private reasoning");
                yield return new(TurnEventKind.Text, Text: "partial reply\n⟦pending");
                await app.Continue.Task.WaitAsync(cancellationToken);
            }
            var reply = prompt.EndsWith("large", StringComparison.Ordinal) ? new string('x', 40000) + "🙂" : "reply to " + prompt;
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant,
                reply + "\n⟦private headline⟧", Reasoning: "private reasoning"));
        }
    }
}
