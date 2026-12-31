using QwenPaw.Core;
using QwenPaw.Storage;
using Xunit;

namespace QwenPaw.Loops.Tests;

public abstract class LoopTestBase : IDisposable
{
    protected readonly string Root = Directory.CreateTempSubdirectory("qwenpaw-loop-").FullName;
    protected readonly PawStore Store;
    protected readonly ChatSpec Chat;
    protected readonly LoopService Service;
    protected string Id => Chat.Id;
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected LoopTestBase()
    {
        Store = new(Root);
        Store.SaveProvider(new ProviderProfile("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
        Store.SaveAgent(new("main", "Coordinator", "Main agent", "test"));
        Chat = ChatSpec.Create("main", sessionId: "shared");
        Store.SaveChat(Chat);
        Service = new(Store);
    }

    protected static Task<WorkerResult> Work(WorkerInput input, CancellationToken token) =>
        Task.FromResult(new WorkerResult("Proposed result", 5, 1));

    protected static Task<VerifierResult> Pass(VerifierInput input, CancellationToken token) =>
        Task.FromResult(new VerifierResult(LoopVerdict.Passed, "Observed expected result.", 2, 1));

    public void Dispose()
    {
        Store.Dispose();
        Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
