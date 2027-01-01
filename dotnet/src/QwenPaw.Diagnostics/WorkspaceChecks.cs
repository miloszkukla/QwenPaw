using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Workspace;

namespace QwenPaw.Diagnostics;

internal sealed partial class Inspection
{
    private void CheckWorkspace(string root, Snapshot db, AgentProfile agent)
    {
        Check("workspace.policy", "Workspace", "Workspace protection settings are malformed.",
            "Review shell access and protection rules for this agent.", () =>
            {
                var policy = JsonSerializer.Deserialize<WorkspaceSecurityOptions>(
                    db.Setting("security:" + agent.Id) ?? "{}", PawHost.Json);
                if (policy == null || !Enum.IsDefined(policy.Isolation) || policy.ProtectedPaths?.Count > 128 ||
                    policy.DeniedTools?.Count > 64 || policy.DenyRules?.Count > 64 ||
                    policy.ProtectedPaths?.Any(string.IsNullOrWhiteSpace) == true ||
                    policy.DeniedTools?.Any(string.IsNullOrWhiteSpace) == true)
                    throw new InvalidDataException();
                if (agent.ToolsEnabled && agent.ShellEnabled && policy.Isolation == WorkspaceIsolation.None &&
                    agent.DisabledTools?.Contains("execute_shell_command") != true &&
                    policy.DeniedTools?.Contains("execute_shell_command") != true)
                    Warn("workspace.policy", "Workspace", "Shell tools are enabled without required isolation.",
                        "Require shell isolation or disable shell tools if they are unnecessary.");
                else
                    Pass("workspace.policy", "Workspace", "Shell access is disabled or requires isolation.");
            });

        Check("workspace.directory", "Workspace", "The workspace is linked, invalid or inaccessible.",
            "Check workspace ownership and use a local directory without links.", () =>
            {
                string parent = Path.Combine(root, "workspaces");
                string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(agent.Id)));
                string path = Path.Combine(parent, name);
                if (!LocalFiles.DirectoryExists(parent) || !LocalFiles.DirectoryExists(path))
                {
                    Skip("workspace.directory", "Workspace", "The workspace has not been initialized.",
                        "Open Files for this agent to initialize it.");
                    Skip("skill.files", "Skills", "A workspace is needed to check custom skills.");
                    return;
                }
                CheckPermissions(path, "workspace.directory", "Workspace");
                CheckPersona(path, db, agent.Id);
                CheckSkills(path);
            });
    }

    private void CheckPersona(string path, Snapshot db, string agentId)
    {
        Check("workspace.persona", "Workspace", "The persona selection or a selected document is invalid.",
            "Review the selected Markdown files and remove links or invalid names.", () =>
            {
                var persona = JsonSerializer.Deserialize<AgentPersona>(db.Setting("persona:" + agentId) ?? "{}", PawHost.Json);
                if (persona?.Language is not ("en" or "zh" or "ru")) throw new InvalidDataException();
                IReadOnlyList<string> files = persona.Files ?? WorkspaceService.DefaultPersonaFiles;
                if (files.Count > WorkspaceService.MaxPersonaFiles) throw new InvalidDataException();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int missing = 0;
                foreach (string name in files)
                {
                    Token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Length > 255 ||
                        name[0] is '.' or '~' || name.Any(char.IsControl) ||
                        name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                        !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("BOOTSTRAP.md", StringComparison.OrdinalIgnoreCase) ||
                        !names.Add(name.Normalize()) || WorkspaceService.ContainsCredentials(name))
                        throw new InvalidDataException();
                    // Respect protected documents. Only inspect the selected file's metadata.
                    if (LocalFiles.FileAt(Path.Combine(path, name)) is not { Length: <= WorkspaceService.MaxPersonaFileBytes })
                        missing++;
                }
                if (missing > 0) Warn("workspace.persona", "Workspace", $"{missing} persona documents are missing or oversized.",
                    "Review the selected files in Persona.");
                else if (files.Count == 0) Skip("workspace.persona", "Workspace", "No persona documents selected.");
                else Pass("workspace.persona", "Workspace", "Selected persona documents are present and within size limits.");
            });
    }

    private void CheckSkills(string path)
    {
        Check("skill.files", "Skills", "A skill manifest or custom skill is malformed, inaccessible or linked.",
            "Check skill.json and each custom SKILL.md, including the folder name and front matter.", () =>
            {
                var reviews = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (LocalFiles.FileAt(Path.Combine(path, "skill.json")) is { } file)
                {
                    using var document = JsonDocument.Parse(LocalFiles.Read(file, 1024 * 1024),
                        new JsonDocumentOptions { AllowDuplicateProperties = false });
                    var entries = document.RootElement.GetProperty("skills");
                    foreach (var item in entries.EnumerateObject())
                    {
                        Token.ThrowIfCancellationRequested();
                        if (!item.Value.GetProperty("enabled").GetBoolean()) continue;
                        if (item.Value.TryGetProperty("source", out var source) && source.GetString() == "builtin") continue;
                        reviews.Add(item.Name, item.Value.TryGetProperty("reviewed_sha256", out var hash) ? hash.GetString() : null);
                    }
                }
                int count = 0;
                var directory = Path.Combine(path, "skills");
                if (LocalFiles.DirectoryExists(directory))
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string folder in Directory.EnumerateDirectories(directory))
                    {
                        Token.ThrowIfCancellationRequested();
                        if (++count > 256) throw new InvalidDataException();
                        LocalFiles.RequireDirectory(folder);
                        string name = Path.GetFileName(folder);
                        if (!names.Add(name)) throw new InvalidDataException();
                        var skill = LocalFiles.FileAt(Path.Combine(folder, "SKILL.md")) ?? throw new InvalidDataException();
                        var text = WorkspaceService.DecodeDocument(LocalFiles.Read(skill, 256 * 1024));
                        WorkspaceService.ValidateSkill(name, text);
                        if (reviews.TryGetValue(name, out string? reviewed) &&
                            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))) == reviewed)
                            reviews.Remove(name);
                    }
                }
                Pass("skill.files", "Skills", $"Validated {count} custom skills and checked the workspace manifest.");
                if (reviews.Count > 0)
                    Warn("skill.review", "Skills", $"{reviews.Count} enabled custom skills are missing or have changed.",
                        "Review their current contents before enabling them again.");
            });
    }
}
