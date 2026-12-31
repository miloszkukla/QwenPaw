using System.IO.Compression;

namespace QwenPaw.Checkpoints;

/// <summary>File checkpoints for a host-authorized workspace and session.</summary>
public sealed partial class WorkspaceCheckpoints
{
    private readonly string workspace;
    private readonly string directory;
    private readonly string scope;
    private readonly IWorkspaceGuard? guard;

    public WorkspaceCheckpoints(string workspace, string storageDirectory, string sessionKey, IWorkspaceGuard? guard = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        this.workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var storage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageDirectory));
        if (IsInside(this.workspace, storage) || IsInside(storage, this.workspace))
            throw new ArgumentException("Choose a separate checkpoint storage directory.", nameof(storageDirectory));

        WorkspaceFiles.CheckDirectory(this.workspace);
        var workspaceKey = CheckpointArchive.Hash(this.workspace);
        scope = CheckpointArchive.Hash(workspaceKey + "/" + sessionKey);
        directory = Path.Combine(storage, workspaceKey);
        this.guard = guard;
    }

    private static bool IsInside(string parent, string path)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private CheckpointLease Acquire(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new CheckpointLease(workspace, directory, scope);
    }

    public Task<CheckpointInfo> SnapshotAsync(string name, CancellationToken cancellationToken = default) =>
        SnapshotConversationAsync(name, null, cancellationToken);

    public async Task<CheckpointInfo> SnapshotConversationAsync(string name, ConversationAnchor? conversation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var mutex = Acquire(cancellationToken);
        var state = await ReadHistoryAsync(mutex, cancellationToken);
        await using var lease = guard is null ? null : await guard.QuiesceAsync(workspace, cancellationToken);
        var checkpoint = await mutex.Store.SaveAsync(name, cancellationToken, conversation: conversation);
        if (state.Revision != null)
            await WriteHistoryAsync(mutex, Register(state, checkpoint), CancellationToken.None);
        return checkpoint;
    }

    public async Task<IReadOnlyList<CheckpointInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var mutex = Acquire(cancellationToken);
        return (await InventoryAsync(mutex, cancellationToken)).Select(item => item.Info).ToArray();
    }

    /// <summary>Preview the changes since a checkpoint without writing workspace files.</summary>
    public async Task<IReadOnlyList<FileChange>> DiffAsync(
        string checkpointId, string? compareToId = null, CancellationToken cancellationToken = default)
    {
        await using var mutex = Acquire(cancellationToken);
        var store = mutex.Store;
        using var target = store.Open(checkpointId);
        var before = await store.ReadAsync(target, checkpointId, cancellationToken);
        Dictionary<string, FileState> after;
        if (compareToId is null)
        {
            await using var lease = guard is null ? null : await guard.QuiesceAsync(workspace, cancellationToken);
            after = await store.ScanAsync(null, cancellationToken);
        }
        else
        {
            using var comparison = store.Open(compareToId);
            after = (await store.ReadAsync(comparison, compareToId, cancellationToken)).Files;
        }

        return before.Files.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => new FileChange(path, before.Files.GetValueOrDefault(path), after.GetValueOrDefault(path)))
            .Where(change => change.Before != change.After).ToArray();
    }

    /// <summary>
    /// Apply only explicitly selected preview entries and return the recovery checkpoint.
    /// Cancellation is observed until the transaction starts. Then commit or rollback finishes first.
    /// </summary>
    public async Task<CheckpointInfo> RestoreAsync(
        string checkpointId, IEnumerable<FileChange> selectedChanges, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedChanges);
        var changes = selectedChanges.Select(change => change with { Path = change.Path.Replace('\\', '/') }).ToArray();
        if (changes.Length == 0 || changes.DistinctBy(change => change.Path).Count() != changes.Length)
            throw new ArgumentException("Select one or more distinct changed files.", nameof(selectedChanges));

        foreach (var change in changes)
            WorkspaceFiles.Validate(change.Path);

        await using var mutex = Acquire(cancellationToken);
        var store = mutex.Store;
        using var target = store.Open(checkpointId);
        var before = await store.ReadAsync(target, checkpointId, cancellationToken);
        await using var lease = guard is null ? null : await guard.QuiesceAsync(workspace, cancellationToken);

        var history = await ReadHistoryAsync(mutex, cancellationToken);
        var backup = await store.SaveAsync("pre-restore", cancellationToken, current =>
        {
            foreach (var change in changes)
            {
                if (change.Before == change.After || change.Before != before.Files.GetValueOrDefault(change.Path) ||
                    change.After != current.GetValueOrDefault(change.Path))
                    throw new InvalidOperationException($"Stale or invalid preview for '{change.Path}'.");
            }
        });

        using var recovery = store.Open(backup.Id);
        var applied = new Stack<FileChange>();
        try
        {
            foreach (var change in changes)
            {
                await ApplyAsync(target, change.Path, change.Before, change.After);
                applied.Push(change);
            }
            var restored = Register(history, backup) with { HeadId = checkpointId };
            await WriteHistoryAsync(mutex, restored, CancellationToken.None);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (applied.TryPop(out var change))
            {
                try
                {
                    await ApplyAsync(recovery, change.Path, change.After, change.Before);
                }
                catch (Exception rollbackFailure)
                {
                    errors.Add(rollbackFailure);
                }
            }
            if (errors.Count > 1)
                throw new AggregateException($"Rollback incomplete. Recovery checkpoint {backup.Id}.", errors);
            throw;
        }
        return backup;
    }

    private async Task ApplyAsync(ZipArchive archive, string relative, FileState? desired, FileState? expected)
    {
        var parent = Path.GetDirectoryName(Path.Combine(workspace, relative))!;
        WorkspaceFiles.CheckDirectory(workspace);
        using var directory = new CheckedDirectory(parent, create: desired != null);
        var path = Path.Combine(directory.Anchor, Path.GetFileName(relative));

        async Task VerifyCurrentAsync()
        {
            WorkspaceFiles.CheckDirectory(parent);
            var actual = WorkspaceFiles.CheckFile(path)
                ? await CheckpointArchive.InspectAsync(path, null, CancellationToken.None) : null;
            if (actual != expected)
                throw new IOException($"Workspace file changed during restore '{relative}'.");
        }

        if (desired is null)
        {
            await VerifyCurrentAsync();
            File.Delete(path);
            return;
        }

        var temp = Path.Combine(directory.Anchor, $".qwenpaw-restore-{Guid.NewGuid():N}");
        var output = WorkspaceFiles.CreatePrivateFile(temp);
        try
        {
            await using (output)
            {
                var entry = archive.GetEntry("files/" + relative) ?? throw new InvalidDataException(relative);
                await using var input = await entry.OpenAsync();
                var hash = await CheckpointArchive.CopyAsync(input, output, desired.Length, CancellationToken.None);
                if (hash != desired.Sha256)
                    throw new InvalidDataException($"Content verification failed for '{relative}'.");
                output.Flush(flushToDisk: true);
                if (!OperatingSystem.IsWindows() && desired.Mode is { } mode)
                    File.SetUnixFileMode(output.SafeFileHandle, mode);
            }
            await VerifyCurrentAsync();
            WorkspaceFiles.CheckDirectory(parent);
            File.Move(temp, path, overwrite: expected != null);
        }
        catch
        {
            WorkspaceFiles.CheckDirectory(parent);
            File.Delete(temp);
            throw;
        }
    }
}
