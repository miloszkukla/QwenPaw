using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public abstract class WorkspaceFixture : IDisposable
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("paw-tests-");

    protected WorkspaceFixture()
    {
        Workspace = new WorkspaceService(Path.Combine(sandbox.FullName, "agent"));
        Outside = Path.Combine(sandbox.FullName, "outside");
        Directory.CreateDirectory(Outside);
    }

    protected WorkspaceService Workspace { get; }
    protected string Outside { get; }
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected string Local(string path) => Path.Combine(Workspace.Root, path);
    protected Task<ChatMessage> Tool(string name, object args) =>
        Workspace.ExecuteAsync(new ToolCall("request", name, JsonSerializer.Serialize(args)), Ct);

    public void Dispose()
    {
        sandbox.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
