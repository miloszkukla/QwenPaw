namespace QwenPaw.Market;

public sealed record MarketItem(
    string Source, string Slug, string Name, string Description = "", string Version = "",
    string Author = "", string SourceUrl = "", string Sha256 = "", string Category = "",
    bool Installed = false, bool UpdateAvailable = false);

public sealed record MarketPage(IReadOnlyList<MarketItem> Results, bool HasMore, int? Total, string Source);

public sealed record InstalledSkill(
    string Name, string Description, bool Enabled, bool BuiltIn, string Revision,
    string Source, string Slug, string Version, string Sha256, bool Modified, bool Managed);

public sealed record MarketCategory(string Id, string English, string Chinese);

/// <summary>Immutable content and the installed revision seen during preview.</summary>
public sealed class SkillPreview
{
    internal SkillPreview(string root, string name, string description, string markdown, string version,
        string source, string slug, string sha256, List<string> files, List<string> warnings, string? expectedRevision,
        SkillScanReport scan, bool checksumVerified, string? historyToken, bool isRollback = false)
    {
        Scan = scan;
        ChecksumVerified = checksumVerified;
        HistoryToken = historyToken;
        IsRollback = isRollback;
        Root = root;
        Name = name;
        Description = description;
        Markdown = markdown;
        Version = version;
        Source = source;
        Slug = slug;
        Sha256 = sha256;
        Files = files.AsReadOnly();
        Warnings = warnings.AsReadOnly();
        ExpectedRevision = expectedRevision;
    }

    internal string Root { get; }
    internal string? HistoryToken { get; }
    public SkillScanReport Scan { get; }
    public bool ChecksumVerified { get; }
    public bool IsRollback { get; }
    public string Name { get; }
    public string Description { get; }
    public string Markdown { get; }
    public string Version { get; }
    public string Source { get; }
    public string Slug { get; }
    public string Sha256 { get; }
    public IReadOnlyList<string> Files { get; }
    public IReadOnlyList<string> Warnings { get; }
    public string? ExpectedRevision { get; }
    public bool IsUpdate => ExpectedRevision != null;
}
