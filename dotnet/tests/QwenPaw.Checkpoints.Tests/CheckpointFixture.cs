namespace QwenPaw.Checkpoints.Tests;

public abstract class CheckpointFixture : IDisposable
{
    protected readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("paw-history-");
    protected string Workspace { get; }
    protected string Storage { get; }
    protected WorkspaceCheckpoints Service { get; }

    protected CheckpointFixture()
    {
        Workspace = Root.CreateSubdirectory("project").FullName;
        Storage = Path.Combine(Root.FullName, "storage");
        Service = Reopen();
    }

    protected WorkspaceCheckpoints Reopen(string session = "one", IWorkspaceGuard? guard = null) =>
        new(Workspace, Storage, session, guard);

    protected string Write(string content, string relative = "note.md")
    {
        string path = Path.Combine(Workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    protected string Archive(string id) =>
        Directory.EnumerateFiles(Storage, id + ".zip", SearchOption.AllDirectories).Single();

    protected string SessionFolder(string id) => Path.GetDirectoryName(Archive(id))!;

    protected async Task<CheckpointInfo> Capture(string text)
    {
        Write(text);
        return Assert.IsType<CheckpointInfo>(await Service.TryAutoSnapshotAsync("an ordinary response"));
    }

    protected sealed class Guard(Func<Task> enter) : IWorkspaceGuard, IAsyncDisposable
    {
        public bool Released { get; private set; }

        public async ValueTask<IAsyncDisposable> QuiesceAsync(string workspace, CancellationToken token)
        {
            await enter();
            return this;
        }

        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose()
    {
        Root.Delete(true);
        GC.SuppressFinalize(this);
    }
}
