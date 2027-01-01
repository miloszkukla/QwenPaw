using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace QwenPaw.Workspace;

public sealed record WorkspaceSkill(string Name, string Description, bool Enabled, bool BuiltIn);

public sealed partial class WorkspaceService
{
    private const int SkillLimit = 256 * 1024;
    private static readonly Regex SkillName = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,95}\z", RegexOptions.NonBacktracking);
    private static readonly Lazy<Dictionary<string, SkillSource>> Bundled = new(() => LoadBundled("en"));
    private static readonly Lazy<Dictionary<string, SkillSource>> ChineseBundled = new(() => LoadBundled("zh"));

    private sealed record SkillSource(string Name, string Description, string Markdown, bool BuiltIn)
    {
        public string Digest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Markdown)));
    }

    private static string Resource(string path)
    {
        var assembly = typeof(WorkspaceService).Assembly;
        string? actual = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Replace('\\', '/') == path);
        using var stream = assembly.GetManifestResourceStream(actual ?? path)
            ?? throw new FileNotFoundException("Missing bundled workspace resource.", path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static Dictionary<string, SkillSource> LoadBundled(string language)
    {
        var skills = new Dictionary<string, SkillSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in typeof(WorkspaceService).Assembly.GetManifestResourceNames())
        {
            string path = resource.Replace('\\', '/');
            if (!path.StartsWith("Skills/", StringComparison.Ordinal) || !path.EndsWith($"-{language}/SKILL.md", StringComparison.Ordinal))
                continue;
            string markdown = Resource(path);
            var (name, description) = Metadata(markdown);
            if (name != null && SkillName.IsMatch(name))
                skills.Add(name, new(name, description, markdown, true));
        }
        return skills;
    }

    private static (string? Name, string Description) Metadata(string markdown)
    {
        using var reader = new StringReader(markdown);
        var first = reader.ReadLine();
        if (first?.Trim() != "---")
            return (null, first?.TrimStart('#', ' ') ?? "");

        string? name = null;
        string description = "";
        bool multiline = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.Trim() == "---")
                return (name, description);
            if (multiline && line.StartsWith(' '))
            {
                description = (description + " " + line.Trim()).Trim();
                continue;
            }

            multiline = false;
            if (line.StartsWith("name:", StringComparison.Ordinal))
                name = line[5..].Trim().Trim('"', '\'');
            else if (line.StartsWith("description:", StringComparison.Ordinal))
            {
                description = line[12..].Trim().Trim('"', '\'').Replace("\\\"", "\"");
                if (description is ">" or ">-" or "|" or "|-")
                {
                    multiline = true;
                    description = "";
                }
            }
        }
        throw new InvalidDataException("The skill front matter needs a closing --- line.");
    }

    private static void CheckSkillName(string name)
    {
        if (!SkillName.IsMatch(name) || !WorkspacePath.AllowedName(name))
            throw new ArgumentException("Choose a skill name with letters, digits, underscores or hyphens.");
    }

    public static string DecodeDocument(byte[] data) => WorkspaceText.Decode(data).Content;

    public static void ValidateSkill(string name, string markdown) => _ = ParseCustomSkill(name, markdown);

    private static SkillSource ParseCustomSkill(string name, string markdown)
    {
        CheckSkillName(name);
        if (Bundled.Value.ContainsKey(name))
            throw new InvalidOperationException("Bundled skills are read-only. Choose a different name.");
        if (string.IsNullOrWhiteSpace(markdown) || Encoding.UTF8.GetByteCount(markdown) > SkillLimit)
            throw new InvalidDataException("SKILL.md must contain between 1 byte and 256 KiB.");
        var metadata = Metadata(markdown);
        if (metadata.Name != null && metadata.Name != name)
            throw new InvalidDataException("The skill name and front matter name must match.");
        return new(name, Clip(metadata.Description, 1024), markdown, false);
    }

    private SkillSource Source(string name)
    {
        CheckSkillName(name);
        if (Bundled.Value.TryGetValue(name, out var item))
            return item;
        return ParseCustomSkill(name, ReadText($"skills/{name}/SKILL.md", default, SkillLimit, skills: true));
    }

    private JsonObject ReadManifest()
    {
        try
        {
            var data = ReadFile("skill.json", 1024 * 1024, default, skills: true);
            if (JsonNode.Parse(data, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) is JsonObject root && root["skills"] is JsonObject)
                return root;
            throw new InvalidDataException("The workspace skills manifest has an invalid shape.");
        }
        catch (FileNotFoundException)
        {
            return new JsonObject
            {
                ["schema_version"] = "workspace-skill-manifest.v1",
                ["version"] = 0,
                ["skills"] = new JsonObject()
            };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The workspace skills manifest is not valid JSON.", ex);
        }
    }

    private void SaveManifest(JsonObject manifest)
    {
        int version = manifest["version"] is JsonValue value && value.TryGetValue<int>(out int current) ? current : 0;
        manifest["version"] = checked(version + 1);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (bytes.Length > 1024 * 1024)
            throw new IOException("The workspace skills manifest is full.");
        WriteFile("skill.json", bytes, default, skills: true);
    }

    private static bool IsEnabled(SkillSource item, JsonObject? manifest)
    {
        if (manifest == null)
            return false;
        if (manifest["skills"]![item.Name] is not JsonObject entry)
            return item.BuiltIn && item.Name == "file_reader";
        if (entry["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out bool enabled) || !enabled)
            return false;
        return item.BuiltIn || (entry["reviewed_sha256"] is JsonValue digest &&
            digest.TryGetValue<string>(out string? hash) && hash == item.Digest);
    }

    public IReadOnlyList<WorkspaceSkill> ListSkills()
    {
        JsonObject? manifest;
        try
        {
            manifest = ReadManifest();
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            manifest = null; // A broken or inaccessible manifest cannot authorize any skill.
        }

        var items = new List<WorkspaceSkill>();
        void Add(SkillSource entry) =>
            items.Add(new(entry.Name, entry.Description, IsEnabled(entry, manifest), entry.BuiltIn));

        foreach (var bundled in Bundled.Value.Values)
            Add(bundled);
        try
        {
            using var folder = new WorkspacePath(this, "skills", skills: true, pinDirectory: true);
            if (Directory.Exists(folder.FullName))
            {
                foreach (var directory in new DirectoryInfo(folder.FullName).EnumerateDirectories().Take(256))
                {
                    if (!SkillName.IsMatch(directory.Name) || !WorkspacePath.AllowedName(directory.Name) ||
                        Bundled.Value.ContainsKey(directory.Name) || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    try
                    {
                        Add(Source(directory.Name));
                    }
                    catch (Exception ex) when (Unavailable(ex)) { }
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return items.OrderByDescending(s => s.Enabled).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Desktop preview includes disabled skills, unlike the model-facing read_skill tool.</summary>
    public string ReadSkill(string name) => Source(name).Markdown;

    public string ReadSkill(string name, string language) => Localize(Source(name), language);

    private static string Localize(SkillSource item, string language)
    {
        if (item.BuiltIn && language.Equals("zh", StringComparison.OrdinalIgnoreCase) &&
            ChineseBundled.Value.TryGetValue(item.Name, out var translation))
            return translation.Markdown;
        return item.Markdown;
    }

    private string ReadEnabledSkill(string name, string language)
    {
        var item = Source(name);
        if (!IsEnabled(item, ReadManifest()))
            throw new UnauthorizedAccessException("This skill must be reviewed and enabled in the workspace.");
        return Localize(item, language);
    }

    public void SetSkillEnabled(string name, bool enabled)
    {
        lock (Writer)
        {
            var item = Source(name);
            var manifest = ReadManifest();
            var skills = manifest["skills"]!.AsObject();
            if (skills[item.Name] is not JsonObject entry)
                skills[item.Name] = entry = new JsonObject { ["channels"] = new JsonArray("all") };
            entry["enabled"] = enabled;
            entry["source"] = item.BuiltIn ? "builtin" : "customized";
            if (!item.BuiltIn)
                entry["reviewed_sha256"] = enabled ? item.Digest : null;
            SaveManifest(manifest);
        }
    }

    public void SaveSkill(string name, string markdown)
    {
        var item = ParseCustomSkill(name, markdown);
        byte[] bytes = WorkspaceText.New("SKILL.md").Encode(item.Markdown);
        lock (Writer)
        {
            var manifest = ReadManifest();
            // The previous review digest cannot authorize changed content.
            WriteFile($"skills/{name}/SKILL.md", bytes, default, skills: true);
            manifest["skills"]![name] = new JsonObject
            {
                ["enabled"] = false, ["source"] = "customized", ["channels"] = new JsonArray("all")
            };
            SaveManifest(manifest);
        }
    }

    public void DeleteSkill(string name)
    {
        CheckSkillName(name);
        if (Bundled.Value.ContainsKey(name))
            throw new InvalidOperationException("Bundled skills can be disabled but cannot be deleted.");
        lock (Writer)
        {
            using var file = new WorkspacePath(this, $"skills/{name}/SKILL.md", skills: true);
            if (!File.Exists(file.FullName))
                throw new FileNotFoundException("No such custom skill.");
            var manifest = ReadManifest();
            manifest["skills"]!.AsObject().Remove(name);
            SaveManifest(manifest);
            File.Delete(file.FullName);
            using var folder = new WorkspacePath(this, $"skills/{name}", skills: true);
            if (!Directory.EnumerateFileSystemEntries(folder.FullName).Any())
                Directory.Delete(folder.FullName);
        }
    }
}
