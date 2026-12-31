using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.PowerContext.Tests;

public sealed class ApprovalTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RuntimeRequiresTheSpecificApprovalBeforeEachRemoteTool(bool interactive, bool approve)
    {
        using var profile = new Profile();
        using var service = profile.Create();
        using var store = new PawStore(profile.Root);
        store.SaveProvider(new("fake", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
        store.SaveAgent(new("worker", "Worker", "Review", "fake"));
        var chat = ChatSpec.Create("worker");
        store.SaveChat(chat);
        var files = new WorkspaceService(Path.Combine(profile.Root, "workspace"));
        var loop = new Script();
        await using var runtime = new PawRuntime(profile.Root, store, loop, _ => service.Attach(files));
        var run = runtime.Start(chat.Id, "test memory", options: new(Interactive: interactive));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Profile.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var decisions = new HashSet<string>();
        await foreach (var snapshot in run.WatchAsync(timeout.Token))
        {
            if (snapshot.Approval is { } approval && decisions.Add(approval.Id))
            {
                Assert.True(interactive);
                Assert.Equal(Script.Calls[decisions.Count - 1], approval.Call);
                Assert.Contains("https://pc.invalid", approval.Warning);
                Assert.Equal(approve ? decisions.Count - 1 : 0, profile.Server.Requests.Count);
                Assert.False(runtime.Decide(chat.Id, approval.RunId, "another-approval", true));
                Assert.True(runtime.Decide(chat.Id, approval.RunId, approval.Id, approve));
            }
            if (snapshot.IsTerminal) break;
        }
        var final = await run.Completion.WaitAsync(timeout.Token);
        Assert.Equal(RunState.Completed, final.State);
        Assert.Equal(interactive ? 2 : 0, decisions.Count);
        Assert.Equal(2, loop.Results.Count);
        Assert.All(loop.Results, message => Assert.Equal(!approve, message.IsError));
        if (approve)
            Assert.Equal(["/proxy/v1/memory/search", "/proxy/v1/memory/remember"],
                profile.Server.Requests.Select(r => r.Uri.AbsolutePath));
        else Assert.Empty(profile.Server.Requests);
    }

    private sealed class Script : IAgentLoop
    {
        internal static readonly ToolCall[] Calls =
        [
            new("read", "memory_search", """{"query":"project"}"""),
            new("write", "memory_remember", """{"kind":"fact","text":"decision"}""")
        ];

        internal List<ChatMessage> Results { get; } = [];

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(["fake"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var call in Calls)
            {
                Assert.True(Assert.Single(request.Tools, t => t.Name == call.Name).RequiresApproval);
                yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "", [call]));
                var result = await execute(call, cancellationToken);
                Results.Add(result);
                yield return new(TurnEventKind.Message, Message: result);
            }
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, "done"));
        }
    }
}
