using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public abstract class MemoryFixture : IDisposable
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("paw-memory-tests-");
    protected static readonly DateOnly Day = new(2026, 12, 31);
    protected static readonly DateTimeOffset Time = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    protected MemoryFixture()
    {
        Workspace = new WorkspaceService(Path.Combine(sandbox.FullName, "agent"));
        Memory = new MemoryService(Workspace, timeZone: TimeZoneInfo.Utc);
    }

    protected WorkspaceService Workspace { get; }
    protected MemoryService Memory { get; }
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected static ChatSpec Chat => ChatSpec.Create("pilot", "Configuration", "private-session", "private-user");
    protected static ChatMessage User(string text) => new(Role.User, text) { CreatedAt = Time };
    protected static ChatMessage Assistant(string text) => new(Role.Assistant, text) { CreatedAt = Time };

    public void Dispose()
    {
        sandbox.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
