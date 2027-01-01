namespace QwenPaw.Portability;

public sealed record ArchiveReport(string Sha256, int FileCount, long Bytes, int Agents, int Chats,
    int Jobs, int Checkpoints, IReadOnlyList<string> Excluded)
{
    public int CreatorProjects { get; init; }
    public int DataSets { get; init; }
    public int AnalysisResults { get; init; }
    public int Loops { get; init; }
    public int KanbanCards { get; init; }
    public int SharedSkills { get; init; }
    public int SharedSkillRevisions { get; init; }
}

public sealed record MigrationScroll(string Source, bool Enabled, double TriggerRatio, double ReserveRatio,
    bool GenerateSummaries, double SummaryTimeoutSeconds, int HistoryRetentionDays, int ToolPreviewBytes,
    bool PruneToolResults = true);

public sealed record MigrationAgent(string Id, string Name, int Documents, int Skills, int Jobs,
    int Chats, int Messages, IReadOnlyList<string> Files)
{
    public MigrationScroll? Scroll { get; init; }
    public int ClearedMessages { get; init; }
    public int ReplacedMessages { get; init; }
    public int SuppressedLegacyGenerations { get; init; }
    public int ResumedScrollChats { get; init; }
    public int ResumedScrollSummaries { get; init; }
    public int SkippedScrollCheckpoints { get; init; }
}

public sealed record MigrationPlan(string Fingerprint, IReadOnlyList<MigrationAgent> Agents,
    IReadOnlyList<string> Warnings)
{
    public int KanbanCards { get; init; }
    public int Missions { get; init; }
    public int CreatorProjects { get; init; }
    public int ScrollSettings => Agents.Count(agent => agent.Scroll != null);
    public int ResumedScrollChats => Agents.Sum(agent => agent.ResumedScrollChats);
    public int ResumedScrollSummaries => Agents.Sum(agent => agent.ResumedScrollSummaries);
    public int SkippedScrollCheckpoints => Agents.Sum(agent => agent.SkippedScrollCheckpoints);
}

public sealed record MigrationReport(int Agents, int Documents, int Skills, int Jobs, int Chats, int Messages,
    IReadOnlyList<string> Warnings)
{
    public int KanbanCards { get; init; }
    public int Missions { get; init; }
    public int CreatorProjects { get; init; }
    public int ScrollSettings { get; init; }
    public int ClearedMessages { get; init; }
    public int ReplacedMessages { get; init; }
    public int SuppressedLegacyGenerations { get; init; }
    public int ResumedScrollChats { get; init; }
    public int ResumedScrollSummaries { get; init; }
    public int SkippedScrollCheckpoints { get; init; }
}

internal sealed record Member(string Path, long Length, string Sha256);
internal sealed record Manifest(int Version, Member[] Files, string[] Directories,
    Dictionary<string, string> CheckpointRoots, string[] Excluded, PoolBinding? SharedPool = null);
