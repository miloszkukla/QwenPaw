namespace QwenPaw.Checkpoints;

/// <summary>Automatic snapshots are opt-in. MaxAutomatic is a hard limit on retained automatic snapshots.</summary>
public sealed record CheckpointOptions(bool Automatic = false, int KeepCount = 20, int KeepDays = 7,
    int PreRestoreDays = 7, double DebounceSeconds = 1.5, int MaxAutomatic = 100);

public enum CheckpointKind
{
    Manual,
    Automatic,
    PreRestore
}

public sealed record CheckpointTimelineEntry(string Id, string Name, DateTimeOffset CreatedUtc, int FileCount,
    bool IsPreRestore, int Index, CheckpointKind Kind, bool IsHead, string? ParentId, long Bytes)
{
    public ConversationAnchor? Conversation { get; init; }
    public CheckpointInfo Info => new(Id, Name, CreatedUtc, FileCount, IsPreRestore) { Conversation = Conversation };
}

public sealed record CheckpointRestorePreview(CheckpointInfo Target, IReadOnlyList<FileChange> Changes);

/// <summary>Only a separate apply call using the exact preview token can remove snapshots.</summary>
public sealed record CheckpointCleanupPlan(string Token, IReadOnlyList<CheckpointTimelineEntry> Remove,
    int Kept, long Bytes, bool IsReset, bool Compact);
