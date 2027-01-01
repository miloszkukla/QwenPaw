using System.Text.Json.Serialization;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed record PoolBuiltIn(string Name, string Language, string PoolName, string Version,
    bool Installed, bool UpdateAvailable, bool Blocked);

public sealed record SkillPoolTarget(string AgentId, WorkspaceService Workspace);

[JsonConverter(typeof(JsonStringEnumConverter<SkillPoolStatus>))]
public enum SkillPoolStatus { Install, Update, Unchanged, Conflict, Stale, Installed, Updated, Failed }

public sealed record SkillPoolResult(string AgentId, SkillPoolStatus Status, string Message, string? Revision, bool Enabled);

internal sealed record PoolUpload(SkillPoolTarget Target, string Stamp);
internal sealed record PoolDestination(SkillPoolTarget Target, SkillPoolResult Result, string Stamp, SkillPreview? Change);

/// <summary>One immutable draft for Save, or a published source inspected for removal or distribution.</summary>
public sealed class SkillPoolReview
{
    internal SkillPoolReview(string scope, SkillPreview? change, SkillRemovalPreview? current, SkillScanReport scan,
        string revision, string fingerprint, bool builtIn, PoolUpload? upload)
    {
        Scope = scope;
        Change = change;
        Current = current;
        Scan = scan;
        Warnings = change?.Warnings ?? scan.Findings.Select(finding =>
            $"{finding.Severity} {finding.RuleId} in {finding.File} at line {finding.Line}. {finding.Message}")
            .ToList().AsReadOnly();
        Revision = revision;
        Fingerprint = fingerprint;
        BuiltIn = builtIn;
        Upload = upload;
    }

    internal string Scope { get; }
    internal SkillPreview? Change { get; }
    internal SkillRemovalPreview? Current { get; }
    internal PoolUpload? Upload { get; }

    public string Name => Change?.Name ?? Current!.Installed.Name;
    public string Description => Change?.Description ?? Current!.Installed.Description;
    public string Markdown => Change?.Markdown ?? Current!.Markdown;
    public string Version => Change?.Version ?? Current!.Installed.Version;
    public string Revision { get; }
    public string Sha256 => Change?.Sha256 ?? Current!.Installed.Sha256;
    public string Fingerprint { get; }
    public string? ExpectedRevision => Change?.ExpectedRevision;
    public bool IsUpdate => Change?.IsUpdate == true;
    public bool BuiltIn { get; }
    public IReadOnlyList<string> Files => Change?.Files ?? ["SKILL.md"];
    public IReadOnlyList<string> Warnings { get; }
    public SkillScanReport Scan { get; }
}

/// <summary>Selected workspaces and the exact operation reviewed for each one.</summary>
public sealed class SkillPoolSync
{
    internal SkillPoolSync(SkillPoolReview source, PoolDestination[] destinations, string fingerprint)
    {
        Source = source;
        Destinations = destinations;
        Targets = Array.AsReadOnly(destinations.Select(x => x.Result).ToArray());
        Fingerprint = fingerprint;
    }

    internal PoolDestination[] Destinations { get; }
    public SkillPoolReview Source { get; }
    public IReadOnlyList<SkillPoolResult> Targets { get; }
    public string Fingerprint { get; }
}
