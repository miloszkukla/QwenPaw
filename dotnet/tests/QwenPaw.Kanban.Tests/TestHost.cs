using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;
using Xunit;

namespace QwenPaw.Kanban.Tests;

internal sealed class Profile : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("qwenpaw-kanban-").FullName;

    internal TestHost Open(TimeProvider? clock = null) => new(Root, clock);
    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed class TestHost : IAsyncDisposable
{
    private readonly string _root;

    internal TestHost(string root, TimeProvider? clock = null)
    {
        _root = root;
        Store = new PawStore(root);
        if (Store.Agents().Count == 0)
        {
            Store.SaveProvider(new ProviderProfile("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
            Store.SaveAgent(new("main", "Coordinator", "First agent", "test"));
            Store.SaveAgent(new("other", "Analyst", "Second agent", "test"));
        }
        Inbox = new InboxStore(root);
        Runtime = new PawRuntime(root, Store, new ScriptedLoop(this), a => Workspace(a.Id));
        Tasks = new BackgroundTasks(Inbox, Store, Runtime);
        Board = new KanbanService(Store, Runtime, Tasks, clock);
    }

    internal PawStore Store { get; }
    internal InboxStore Inbox { get; }
    internal PawRuntime Runtime { get; }
    internal BackgroundTasks Tasks { get; }
    internal KanbanService Board { get; }
    internal ConcurrentQueue<TurnRequest> Requests { get; } = new();
    internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal WorkspaceService Workspace(string id) => new(Path.Combine(_root, "workspace", id));
    internal CancellationToken Token => TestContext.Current.CancellationToken;

    internal async Task Wait(Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(10, limit.Token);
    }

    internal async Task<KanbanCard> Finished(string id)
    {
        await Wait(() => Board.Get(id).Column != KanbanColumn.InProgress);
        return Board.Get(id);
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
            using var json = JsonDocument.Parse(prompt[(prompt.IndexOf('\n') + 1)..]);
            var title = json.RootElement.GetProperty("title").GetString()!;
            if (title == "fail") throw new InvalidOperationException("private provider error");
            if (title == "write")
            {
                var call = new ToolCall("write", "write_file", """{"file_path":"output.md","content":"approved"}""", "private signature");
                yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                var tool = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: tool);
            }
            if (title == "drain")
            {
                yield return new(TurnEventKind.Text, Text: "started");
                try { await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await app.Continue.Task.WaitAsync(TimeSpan.FromSeconds(10), app.Token);
                    throw;
                }
            }
            if (title == "hold")
            {
                yield return new(TurnEventKind.Reasoning, Text: "private reasoning");
                yield return new(TurnEventKind.Text, Text: "partial reply\n⟦pending");
                await app.Continue.Task.WaitAsync(cancellationToken);
            }
            var reply = title == "large" ? new string('x', 40000) + "🙂" : "reply to " + title;
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant,
                reply + "\n⟦private headline⟧", Reasoning: "private reasoning"));
        }
    }
}
