using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenPaw.Workspace;

/// <summary>Package provenance is kept out of the model-visible instructions.</summary>
public sealed record SkillOrigin(string Source, string Slug, string Version, string Sha256, string Revision)
{
    // A publisher may change the version or the ZIP while keeping SKILL.md identical.
    [System.Text.Json.Serialization.JsonIgnore]
    public string PackageRevision => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{Source}\0{Slug}\0{Version}\0{Sha256}\0{Revision}")));
}

public sealed partial class WorkspaceService
{
    public static bool IsSafePackageSegment(string segment) => WorkspacePath.AllowedName(segment);

    /// <summary>Validate a proposed package with the same parser and limits as the skill loader.</summary>
    public static (string Name, string Description) InspectSkillPackage(string markdown)
    {
        if (markdown.Length > SkillLimit || ContainsCredentials(markdown))
            throw new InvalidDataException("A skill must fit within 256 KiB and contain no credentials.");
        string name = Metadata(markdown).Name ?? throw new InvalidDataException("Missing skill name.");
        var skill = ParseCustomSkill(name, markdown);
        if (string.IsNullOrWhiteSpace(skill.Description))
            throw new InvalidDataException("Missing skill description.");
        return (skill.Name, skill.Description);
    }

    public SkillOrigin? GetSkillOrigin(string name)
    {
        CheckSkillName(name);
        return Origin(ReadManifest()["skills"]![name] as JsonObject);
    }

    public IReadOnlyDictionary<string, SkillOrigin> GetSkillOrigins()
    {
        var result = new Dictionary<string, SkillOrigin>();
        foreach (var (name, entry) in ReadManifest()["skills"]!.AsObject())
        {
            if (Origin(entry as JsonObject) is { } origin)
                result.Add(name, origin);
        }
        return result;
    }

    private static SkillOrigin? Origin(JsonObject? entry)
    {
        try
        {
            if (entry?["package"] is JsonObject node && node.Deserialize<SkillOrigin>() is
                { Source.Length: > 0, Slug.Length: > 0, Version: not null, Sha256.Length: 64, Revision.Length: 64 } origin)
                return origin;
        }
        catch (JsonException) { }
        return null;
    }

    public void ImportSkill(string name, string markdown, SkillOrigin package, string? expectedRevision = null)
    {
        var item = ParseCustomSkill(name, markdown);
        if (item.Digest != package.Revision || ContainsCredentials(markdown))
            throw new InvalidDataException("The reviewed skill differs from the proposed contents or contains credentials.");
        var data = WorkspaceText.New("SKILL.md").Encode(markdown);
        lock (Writer)
        {
            var manifest = ReadManifest();
            var skills = manifest["skills"]!.AsObject();
            if (expectedRevision == null)
            {
                if (skills.Any(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("A skill with this name is already registered.");
                using var folder = new WorkspacePath(Root, "skills", skills: true);
                if (Directory.Exists(folder.FullName))
                {
                    int directories = 0;
                    foreach (var path in Directory.EnumerateFileSystemEntries(folder.FullName))
                    {
                        if (Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("A skill directory already uses this name.");
                        if (Directory.Exists(path) && ++directories >= 256)
                            throw new InvalidOperationException("This workspace already has 256 skill directories.");
                    }
                }
            }
            else
            {
                var old = GetSkillOrigin(name);
                if (old == null || old.Source != package.Source || old.Slug != package.Slug ||
                    old.PackageRevision != expectedRevision || Source(name).Digest != old.Revision)
                    throw new InvalidOperationException("The installed source or contents changed. Review the package again.");
            }

            var previous = skills[name]?.DeepClone();
            skills[name] = new JsonObject
            {
                ["enabled"] = false, ["source"] = "customized", ["channels"] = new JsonArray("all"),
                ["package"] = JsonSerializer.SerializeToNode(package)
            };
            // Revoke approval before replacing any instructions, even for an identical re-install.
            SaveManifest(manifest);
            try
            {
                WriteFile($"skills/{name}/SKILL.md", data, default, skills: true);
            }
            catch
            {
                if (previous == null)
                    skills.Remove(name);
                else
                    skills[name] = previous;
                SaveManifest(manifest);
                throw;
            }
        }
    }

    public void DeleteImportedSkill(string name, string expectedRevision)
    {
        lock (Writer)
        {
            var origin = GetSkillOrigin(name);
            if (origin == null || origin.PackageRevision != expectedRevision || Source(name).Digest != origin.Revision)
                throw new InvalidOperationException("Only an unchanged installed package can be removed through the market.");
            DeleteSkill(name);
        }
    }
}
