using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.RemoteMemory.Tests;

public sealed class RuntimeTests
{
    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg, true, true)]
    [InlineData(RemoteMemoryBackend.Adbpg, true, false)]
    [InlineData(RemoteMemoryBackend.Adbpg, false, false)]
    [InlineData(RemoteMemoryBackend.OpenViking, true, true)]
    [InlineData(RemoteMemoryBackend.OpenViking, true, false)]
    [InlineData(RemoteMemoryBackend.OpenViking, false, false)]
    public async Task RuntimeRequiresExactApprovalForRemoteSearch(RemoteMemoryBackend backend, bool interactive, bool approve)
    {
        using var trial = new Trial();
        using var store = new PawStore(trial.Root);
        store.SaveProvider(new("fake", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
        store.SaveAgent(new("worker", "Worker", "Review", "fake"));
        var chat = ChatSpec.Create("worker");
        store.SaveChat(chat);
        using var service = trial.Connect(backend == RemoteMemoryBackend.Adbpg ? Trial.Adbpg : Trial.Viking, chat: chat.Id);
        var files = new WorkspaceService(Path.Combine(trial.Root, "workspace"));
        var loop = new Script();
        await using var runtime = new PawRuntime(trial.Root, store, loop, _ => service.Attach(files));
        var run = runtime.Start(chat.Id, "test memory", options: new(Interactive: interactive));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Trial.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        bool seen = false;
        await foreach (var snapshot in run.WatchAsync(timeout.Token))
        {
            if (snapshot.Approval is { } approval && !seen)
            {
                seen = true;
                Assert.Equal(Script.Call, approval.Call);
                Assert.Contains(".invalid", approval.Warning);
                Assert.Empty(trial.Requests);
                Assert.False(runtime.Decide(chat.Id, approval.RunId, "different-approval", true));
                Assert.True(runtime.Decide(chat.Id, approval.RunId, approval.Id, approve));
            }
            if (snapshot.IsTerminal) break;
        }
        var result = await run.Completion.WaitAsync(timeout.Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(interactive, seen);
        Assert.NotNull(loop.Result);
        Assert.Equal(!approve, loop.Result.IsError);
        if (!approve) Assert.Empty(trial.Requests);
        else if (backend == RemoteMemoryBackend.Adbpg)
            Assert.Equal("/prefix/v3/memories/search/", Assert.Single(trial.Requests).Path);
        else
            Assert.Equal(["/prefix/health", "/prefix/api/v1/search/search"], trial.Requests.Select(r => r.Path));
    }

    private sealed class Script : IAgentLoop
    {
        internal static readonly ToolCall Call = new("read", "memory_search", """{"query":"project"}""");
        internal ChatMessage? Result { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["fake"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Assert.True(Assert.Single(request.Tools, t => t.Name == Call.Name).RequiresApproval);
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [Call]));
            Result = await execute(Call, cancellationToken);
            yield return new(TurnEventKind.Message, Message: Result);
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "done"));
        }
    }
}
