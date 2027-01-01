using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed partial class SkillPool
{
    private static bool IsBundledName(string name) =>
        name.StartsWith("builtin-en-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("builtin-zh-", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<PoolBuiltIn> ListBuiltIns(string language = "en")
    {
        ValidateLanguage(language);
        var installed = List().ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var items = new List<PoolBuiltIn>();
        foreach (var skill in storage.ListSkills().Where(x => x.BuiltIn).OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var name = skill.Name;
            var alias = $"builtin-{language}-{name}";
            var current = installed.GetValueOrDefault(alias);
            var version = "";
            var available = false;
            var blocked = false;
            try
            {
                var text = Packaged(name, language);
                version = SkillMarket.PoolVersion(text);
                WorkspaceService.InspectSkillPackage(text);
                blocked = SkillMarket.ScanMarkdown(text).Blocked ||
                    current != null && (!current.Managed || current.Modified || current.Name != alias ||
                        SkillMarket.OlderPoolVersion(version, current.Version));
                available = current != null && !blocked && current.Sha256 != SkillMarket.PoolDigest(text);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                blocked = true;
            }
            items.Add(new(name, language, alias, version, current != null, available, blocked));
        }
        return items.AsReadOnly();
    }

    /// <summary>Review an explicit, language-specific copy. Never replace a runtime built-in.</summary>
    public SkillPoolReview PreviewBuiltIn(string name, string language = "en", string? expectedRevision = null)
    {
        ValidateLanguage(language);
        return market.PoolLock(() =>
        {
            if (!storage.ListSkills().Any(x => x.BuiltIn && x.Name == name))
                throw new InvalidOperationException("Choose a packaged built-in skill.");
            return Draft(market.PreviewMarkdown(Packaged(name, language)), expectedRevision, builtIn: true);
        });
    }

    private static void ValidateLanguage(string language)
    {
        if (language is not ("en" or "zh"))
            throw new ArgumentException("Choose en or zh for a packaged skill.", nameof(language));
    }

    private string Packaged(string name, string language)
    {
        var text = storage.ReadSkill(name, language);
        if (language == "zh" && text == storage.ReadSkill(name, "en"))
            throw new InvalidDataException("This built-in has no distinct Chinese instructions.");
        if (text.Contains("\nlicense:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("scripts/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This built-in needs additional files. Use the original packaged skill.");
        var marker = "\nname: " + name;
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        var after = index + marker.Length;
        if (index < 0 || after >= text.Length || text[after] is not ('\r' or '\n'))
            throw new InvalidDataException("The built-in does not have a supported name declaration.");
        return text[..index] + "\nname: builtin-" + language + "-" + name + text[after..];
    }
}
