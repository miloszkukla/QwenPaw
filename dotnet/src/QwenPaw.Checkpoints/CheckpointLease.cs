namespace QwenPaw.Checkpoints;

/// <summary>One nonblocking cross-process lock per workspace, including all its sessions.</summary>
internal sealed class CheckpointLease : IAsyncDisposable
{
    private readonly CheckedDirectory owner;
    private readonly CheckedDirectory session;
    private readonly FileStream gate;
    private readonly string location;

    internal string Directory => session.Anchor;
    internal CheckpointArchive Store { get; }

    internal CheckpointLease(string workspace, string root, string scope)
    {
        location = Path.Combine(root, scope);
        owner = new CheckedDirectory(root, create: true);
        try
        {
            gate = WorkspaceFiles.AcquireLock(Path.Combine(owner.Anchor, "active.lock"));
            try
            {
                session = new CheckedDirectory(owner, scope, create: true);
                Store = new CheckpointArchive(workspace, session.Anchor, scope, VerifyLocation);
            }
            catch
            {
                WorkspaceFiles.ReleaseLock(gate);
                throw;
            }
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    internal void VerifyLocation()
    {
        if (OperatingSystem.IsLinux())
        {
            if (new DirectoryInfo(session.Anchor).LinkTarget != location)
                throw new IOException("The checkpoint directory moved during this operation.");
        }
        else WorkspaceFiles.CheckDirectory(location);
    }

    public ValueTask DisposeAsync()
    {
        session.Dispose();
        try { WorkspaceFiles.ReleaseLock(gate); }
        finally { owner.Dispose(); }
        return ValueTask.CompletedTask;
    }
}
