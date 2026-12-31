namespace QwenPaw.Checkpoints;

/// <summary>Pause host writers until the returned lease is disposed.</summary>
public interface IWorkspaceGuard
{
    ValueTask<IAsyncDisposable> QuiesceAsync(string workspace, CancellationToken cancellationToken);
}

public sealed record CheckpointInfo(
    string Id, string Name, DateTimeOffset CreatedUtc, int FileCount, bool IsPreRestore)
{
    public ConversationAnchor? Conversation { get; init; }
}

public sealed record ConversationAnchor(string ChatId, string MessageId)
{
    public void Validate()
    {
        static bool Valid(string? id) => id is { Length: > 0 and <= 256 } && !id.Any(char.IsControl);
        if (!Valid(ChatId) || !Valid(MessageId)) throw new InvalidDataException("Invalid checkpoint conversation.");
    }
}

public sealed record FileState(string Sha256, long Length, UnixFileMode? Mode);

public enum FileChangeKind
{
    Added,
    Deleted,
    Modified
}

/// <summary>Before is the target checkpoint. After is the workspace or comparison checkpoint.</summary>
public sealed record FileChange(string Path, FileState? Before, FileState? After)
{
    public FileChangeKind Kind => Before is null ? FileChangeKind.Added
        : After is null ? FileChangeKind.Deleted : FileChangeKind.Modified;
}
