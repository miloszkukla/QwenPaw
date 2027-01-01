using QwenPaw.Workspace;

namespace QwenPaw.Market;

// Pool operations use the same package parser, scanner, version ordering, workspace
// lock and revision history as the local market. They never construct an HTTP client.
public sealed partial class SkillMarket
{
    internal T PoolLock<T>(Func<T> action) => UnderLock(action);

    internal static string PoolVersion(string markdown) => ReadVersion(markdown);

    internal static bool OlderPoolVersion(string next, string current) => CompareVersions(next, current) < 0;

    internal static string PoolRevision(SkillPreview draft) =>
        new SkillOrigin(draft.Source, draft.Slug, draft.Version, draft.Sha256,
            Digest(Utf8.GetBytes(draft.Markdown))).PackageRevision;

    internal static string PoolDigest(string markdown) => Digest(Utf8.GetBytes(markdown));

    internal SkillPreview PoolPackage(string markdown, string digest) =>
        Review(Text(Utf8.GetBytes(markdown)), digest, ["SKILL.md"], [], null);

    internal string? PoolHistoryToken(string name, string? revision) => CheckHistory(name, revision).Token;
}
