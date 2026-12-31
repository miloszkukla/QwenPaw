namespace QwenPaw.Market;

public sealed record SkillRevision(
    string Revision, string Source, string Slug, string Version, string Sha256, DateTimeOffset CapturedUtc);

public sealed class SkillRemovalPreview
{
    internal SkillRemovalPreview(string root, InstalledSkill installed, string markdown, string? historyToken)
    {
        Root = root;
        Installed = installed;
        Markdown = markdown;
        HistoryToken = historyToken;
    }

    internal string Root { get; }
    internal string? HistoryToken { get; }
    public InstalledSkill Installed { get; }
    public string Markdown { get; }
}
