namespace QwenPaw.Portability;

public sealed record ArchiveReport(string Sha256, int FileCount, long Bytes, int Agents, int Chats,
    int Jobs, int Checkpoints, IReadOnlyList<string> Excluded);

public sealed record MigrationAgent(string Id, string Name, int Documents, int Skills, int Jobs,
    int Chats, int Messages, IReadOnlyList<string> Files);

public sealed record MigrationPlan(string Fingerprint, IReadOnlyList<MigrationAgent> Agents,
    IReadOnlyList<string> Warnings);

public sealed record MigrationReport(int Agents, int Documents, int Skills, int Jobs, int Chats, int Messages,
    IReadOnlyList<string> Warnings);

internal sealed record Member(string Path, long Length, string Sha256);
internal sealed record Manifest(int Version, Member[] Files, string[] Directories,
    Dictionary<string, string> CheckpointRoots, string[] Excluded);
