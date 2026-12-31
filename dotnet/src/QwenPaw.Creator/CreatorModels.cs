using System.Text.Json.Serialization;

namespace QwenPaw.Creator;

public enum CreatorMode { Editing, General, ShortDrama }
public enum CreatorAssetKind { Image, Video, Audio, Document }
public enum CreatorDecision { Pending, Kept, Rejected, Superseded }
public enum CreatorExportFormat { Bundle, Timeline, Subtitles, Video }

public sealed record CreatorAsset(string Id, string Name, CreatorAssetKind Kind, string MediaType,
    long Size, string Sha256, string? Source, DateTimeOffset ImportedAt);

/// <summary>One ordered shot. Times are integer milliseconds. An optional audio source replaces native sound.</summary>
public sealed record CreatorClip(string AssetId, int DurationMs, int StartMs = 0, string? Caption = null,
    string? Shot = null, bool Mute = false, string? AudioAssetId = null, int AudioStartMs = 0);

/// <summary>A null field keeps the current value. An empty script or timeline clears that field.</summary>
public sealed record CreatorEdit(string? Script = null, CreatorClip[]? Timeline = null,
    string? Goal = null, string? Name = null);

public sealed record CreatorContent(string Name, string Goal, string Script, string[] SelectedAssetIds, CreatorClip[] Timeline);

public sealed record CreatorRevision(int Version, string Summary, string Digest,
    DateTimeOffset CreatedAt, int? RestoredFrom = null);

public sealed record CreatorProposal(string Id, string Summary, int BaseVersion, CreatorEdit Edit,
    CreatorDecision Status, DateTimeOffset CreatedAt, DateTimeOffset? ReviewedAt = null, int? AppliedVersion = null);

public sealed record CreatorReview(CreatorProposal Proposal, CreatorContent Before, CreatorContent After);

public sealed record CreatorProject(string Id, CreatorMode Mode, int Width, int Height, CreatorContent Content,
    CreatorAsset[] Assets, CreatorProposal[] Proposals, CreatorRevision[] History,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    [JsonIgnore] public int Version => History[^1].Version;
    [JsonIgnore] public string Name => Content.Name;
    [JsonIgnore] public string Goal => Content.Goal;
    [JsonIgnore] public string Script => Content.Script;
    [JsonIgnore] public CreatorClip[] Timeline => Content.Timeline;
    [JsonIgnore] public string[] SelectedAssetIds => Content.SelectedAssetIds;
    [JsonIgnore] public int DurationMs => Timeline.Sum(clip => clip.DurationMs);
}

public sealed record CreatorSummary(string Id, string Name, CreatorMode Mode, int Version,
    int AssetCount, int PendingCount, int DurationMs, DateTimeOffset UpdatedAt);

public sealed record CreatorExport(string Name, string MediaType, byte[] Data, int Version);
