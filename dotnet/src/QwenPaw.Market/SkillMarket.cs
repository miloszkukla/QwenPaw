using System.Security.Cryptography;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed partial class SkillMarket(WorkspaceService workspace, HttpClient? http = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public IReadOnlyList<InstalledSkill> ListInstalled(string query = "")
    {
        query = query.Trim();
        var result = new List<InstalledSkill>();
        var origins = workspace.GetSkillOrigins();
        foreach (var skill in workspace.ListSkills())
        {
            if (!skill.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !skill.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            var origin = skill.BuiltIn ? null : origins.GetValueOrDefault(skill.Name);
            if (!ValidOrigin(skill.Name, origin))
                origin = null;
            string revision = Digest(Utf8.GetBytes(workspace.ReadSkill(skill.Name)));
            result.Add(new(skill.Name, skill.Description, skill.Enabled, skill.BuiltIn, origin?.PackageRevision ?? revision,
                origin?.Source ?? (skill.BuiltIn ? "builtin" : "custom"), origin?.Slug ?? skill.Name,
                origin?.Version ?? "", origin?.Sha256 ?? revision, origin != null && origin.Revision != revision,
                origin != null));
        }
        return result;
    }

    public InstalledSkill Install(SkillPreview preview) => Apply(preview, update: false);

    public InstalledSkill Update(SkillPreview preview) => Apply(preview, update: true);

    private InstalledSkill Apply(SkillPreview preview, bool update, bool rollback = false)
    {
        if (preview.Scan.Blocked)
            throw new InvalidOperationException("The skill is blocked by a high or critical scanner finding.");
        if (preview.IsRollback != rollback || preview.Root != workspace.Root || preview.IsUpdate != update)
            throw new InvalidOperationException("Preview this package for the selected operation and workspace first.");
        var origin = new SkillOrigin(preview.Source, preview.Slug, preview.Version, preview.Sha256,
            Digest(Utf8.GetBytes(preview.Markdown)));
        return UnderLock(() =>
        {
            if (rollback && !AvailableHistory(preview.Name).Entries.Any(x => x.Revision == origin.PackageRevision))
                throw new InvalidOperationException("The selected revision is no longer available.");
            return SaveBeforeChange(preview.Name, preview.ExpectedRevision, origin.PackageRevision,
                preview.HistoryToken, () =>
                {
                    workspace.ImportSkill(preview.Name, preview.Markdown, origin, preview.ExpectedRevision);
                    return new InstalledSkill(preview.Name, preview.Description, false, false, origin.PackageRevision,
                        origin.Source, origin.Slug, origin.Version, origin.Sha256, false, true);
                });
        });
    }

    public void Remove(string name, string? expectedRevision = null)
    {
        var preview = PreviewRemoval(name);
        if (expectedRevision != null && expectedRevision != preview.Installed.Revision)
            throw new InvalidOperationException("The selected package was replaced. Review it again.");
        Uninstall(preview);
    }

    private static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    private SkillPreview Review(string markdown, string sha256, List<string> files, List<string> warnings, MarketItem? item,
        SkillScanReport? scan = null, bool rollback = false)
    {
        scan ??= ScanMarkdown(markdown);
        string version = ReadVersion(markdown);
        var (name, description) = WorkspaceService.InspectSkillPackage(markdown);
        string source = item?.Source ?? "local";
        string slug = item?.Slug ?? name;
        if (item != null)
        {
            if (item.Sha256.Length == 0 || rollback)
                warnings.Add(rollback ? "Restoring previously saved instructions. No archive was downloaded." :
                    "The catalog did not provide a package checksum.");
            else if (!sha256.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The package checksum differs from the catalog.");
            if (item.Version.Length > 0)
            {
                if (version.Length > 0 && !version.Equals(item.Version, StringComparison.OrdinalIgnoreCase) &&
                    CompareVersions(version, item.Version) != 0)
                    throw new InvalidDataException("The skill version differs from the selected catalog version.");
                version = item.Version;
            }
        }

        string? expected = null;
        var installed = ListInstalled();
        var current = installed.SingleOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (current != null)
        {
            if (!current.Managed || current.Modified || current.Name != name ||
                current.Source != source || current.Slug != slug)
                throw new InvalidOperationException("This name belongs to a different or locally edited skill.");
            if (!rollback && CompareVersions(version, current.Version) < 0)
                throw new InvalidOperationException("The proposed version is older than the installed package.");
            if (CompareVersions(version, current.Version) is null && version != current.Version)
                warnings.Add("These versions cannot be ordered. Check the revision before replacing this skill.");
            if (current.Version == version && current.Sha256 != sha256)
                warnings.Add("The package contents changed without a version change.");
            expected = current.Revision;
        }
        else if (installed.Any(x => x.Managed && x.Source == source && x.Slug == slug))
        {
            throw new InvalidOperationException("The selected package changed its declared skill name.");
        }
        if (scan.Blocked)
            warnings.Add("Installation blocked by a high or critical scan finding.");
        foreach (var finding in scan.Findings)
            warnings.Add($"{finding.Severity} {finding.RuleId} in {finding.File} at line {finding.Line}. {finding.Message}");
        warnings.Add("Review all instructions before enabling. Imported skills start disabled.");
        return new(workspace.Root, name, description, markdown, version, source, slug, sha256, files, warnings, expected,
            scan, !rollback && item?.Sha256.Length == 64, CheckHistory(name, expected).Token, rollback);
    }

    private static int? CompareVersions(string left, string right)
    {
        static (Version? Version, string[] Pre) Parse(string input)
        {
            string value = input.TrimStart('v', 'V').Split('+')[0];
            string[] parts = value.Split('-', 2);
            string[] numbers = parts[0].Split('.');
            if (numbers.Length > 4 || numbers.Any(x => x.Length == 0 || !x.All(char.IsAsciiDigit)))
                return (null, []);
            string normalized = string.Join('.', numbers.Concat(Enumerable.Repeat("0", 4 - numbers.Length)));
            return (Version.TryParse(normalized, out var version) ? version : null,
                parts.Length == 2 ? parts[1].Split('.') : []);
        }

        var a = Parse(left);
        var b = Parse(right);
        if (a.Version == null || b.Version == null)
            return null;
        int result = a.Version.CompareTo(b.Version);
        if (result != 0)
            return result;
        if (a.Pre.Length == 0 || b.Pre.Length == 0)
            return b.Pre.Length.CompareTo(a.Pre.Length);
        for (int i = 0; i < Math.Min(a.Pre.Length, b.Pre.Length); i++)
        {
            bool first = int.TryParse(a.Pre[i], out int x);
            bool second = int.TryParse(b.Pre[i], out int y);
            result = first && second ? x.CompareTo(y) : first ? -1 : second ? 1 :
                string.CompareOrdinal(a.Pre[i], b.Pre[i]);
            if (result != 0)
                return result;
        }
        return a.Pre.Length.CompareTo(b.Pre.Length);
    }
}
