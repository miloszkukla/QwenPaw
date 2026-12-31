namespace QwenPaw.Memory;

public enum DreamAction { Create, Corroborate, Refine, Correct }

public sealed record DreamLink(string Path, string Context, string Relation = "relates_to");

/// <summary>For Refine supply the additional detail. For Correct supply the entire corrected conclusion.</summary>
public sealed record DreamPlan(DreamAction Action, string Name, string Category = "wiki", string? Content = null,
    string? TargetPath = null, DreamLink[]? Relations = null);

public sealed record DreamSource(string Path, string Revision, string Name, string Text, IReadOnlyList<string> Tags);

public sealed record DreamCandidate(string Path, string Name, string Category, string Content, int EvidenceCount,
    bool SameSource);

public sealed record DreamInput(DreamSource Source, IReadOnlyList<DreamCandidate> Candidates, string? Hint);

public delegate Task<DreamPlan?> DreamPlanner(DreamInput input, CancellationToken cancellationToken);

public sealed record DreamEvidence(string Path, string Revision, DreamAction Action, string Name);

public sealed record DreamChange(DreamAction Action, string Path, string SourcePath, string Revision, int EvidenceCount);

public sealed record DreamFailure(string SourcePath, string Error);

public sealed record DreamReport(IReadOnlyList<DreamChange> Changes, IReadOnlyList<DreamFailure> Failures, int Skipped);
