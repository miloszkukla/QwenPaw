using System.Text;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private static readonly string[] TemplateLanguages = ["en", "zh", "ru"];
    private const string BootstrapFile = "BOOTSTRAP.md";

    private static string TemplateLanguage(string? language)
    {
        string code = language?.Trim().ToLowerInvariant().Split('-', '_')[0] ?? "";
        return TemplateLanguages.Contains(code) ? code : "en";
    }

    private static string Template(string language, string name) =>
        Resource(language == "en" ? $"Templates/{name}" : $"Templates/{language}/{name}");

    /// <summary>Create missing localized files without replacing the agent's existing documents.</summary>
    public void InitializeAgentFiles(string language, bool includeOnboarding = false) =>
        ApplyAgentTemplates(language, includeOnboarding);

    /// <summary>On language changes replace only byte-identical copies of bundled templates when requested.</summary>
    public IReadOnlyList<string> ApplyAgentTemplates(string language, bool includeOnboarding = false,
        bool replaceUnmodified = false)
    {
        string code = TemplateLanguage(language);
        var created = new List<string>();
        var names = AgentDocuments.Append("HEARTBEAT.md").Append("CONTACTS.md").Append("MAIL_TRIAGE.md");
        if (includeOnboarding) names = names.Append(BootstrapFile);
        lock (Writer)
        {
            foreach (string name in names)
            {
                if (IsProtected(name)) continue;
                try
                {
                    using var file = new WorkspacePath(this, name);
                    if (Directory.Exists(file.FullName)) continue;
                    bool exists = File.Exists(file.FullName);
                    if (exists && !replaceUnmodified) continue;
                    byte[] localized = Encoding.UTF8.GetBytes(Template(code, name));
                    if (exists)
                    {
                        if (new FileInfo(file.FullName).Length > MaxPersonaFileBytes) continue;
                        byte[] current = ReadFile(name, MaxPersonaFileBytes, default);
                        if (current.AsSpan().SequenceEqual(localized) ||
                            !TemplateLanguages.Any(lang => current.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Template(lang, name)))))
                            continue;
                    }
                    WriteFile(name, localized, default, overwrite: exists);
                    created.Add(name);
                }
                catch (UnauthorizedAccessException) { } // Leave protected files and links untouched.
            }
            foreach (string name in new[] { "memory", "digest" })
            {
                if (IsProtected(name)) continue;
                try { CreateDirectory(name); }
                catch (UnauthorizedAccessException) { }
            }
        }
        return created;
    }
}
