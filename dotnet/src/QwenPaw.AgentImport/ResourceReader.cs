using System.Text.RegularExpressions;

namespace QwenPaw.AgentImport;

internal static partial class ResourceReader
{
    private const string UnsafeName = "Skipped an unsafe resource name.";
    private const string Sensitive = "Skipped a potentially sensitive Markdown resource.";
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking;

    private static readonly Regex SensitiveName = new(
        @"(?:^|[-_. ])(?:auth|credentials?|secrets?|passwords?|tokens?|api[-_]?keys?|private[-_]?keys?|id_rsa|id_ed25519)(?:$|[-_. ])",
        MatchOptions);

    private static readonly Regex Secret = new(
        @"-----BEGIN [\w ]*PRIVATE KEY-----|\bbearer\s+\S+|\b(?:sk-|gh[pousr]_|github_pat_|xox[baprs]-|AKIA)[\w-]{8,}|" +
        """(?:api[-_ ]?key|token|password|passwd|secret|authorization|credentials?|private[-_ ]?key)["']?\s*[:=]\s*\S""",
        MatchOptions);

    private static readonly Regex ActiveContent = new(
        """://|["']command["']\s*[:=]|(?:^|\n)\s*(?:#!|(?:~~~|```)[ \t]*(?:sh|bash|zsh|powershell|cmd|shell)\b|command\s*[:=])""",
        MatchOptions);

    internal static void Read(ImportScan scan)
    {
        scan.Token.ThrowIfCancellationRequested();
        if (scan.Provider == ImportProvider.Codex)
        {
            CodexMemory(scan);
            Skills(scan, "skills", "codex-skill:user", 6);
            CodexInventory(scan);
        }
        else
        {
            QoderMemory(scan);
            bool single = scan.Home.Files("skills", "SKILL.md").Any(file => file.Path == "skills/SKILL.md");
            Skills(scan, "skills", "qoder-skill:user", single ? 0 : 1);
            QoderInventory(scan);
        }
    }

    private static void CodexMemory(ImportScan scan)
    {
        bool consolidated = false;
        foreach (var file in scan.Home.Files("memories", ".md"))
        {
            string path = file.Path;
            if (path is not ("memories/MEMORY.md" or "memories/memory_summary.md")) continue;
            consolidated = true;
            Markdown(scan, ImportKind.Memory, "codex:global", path, Leaf(path));
        }

        // Consolidated memory supersedes the ad hoc inputs. Never scan raw memories or rollout summaries.
        if (!consolidated)
            MemoryFiles(scan, "memories/extensions/ad_hoc/notes", "codex:ad-hoc");
        foreach (string extension in scan.Home.Directories("memories/extensions"))
            foreach (string project in scan.Home.Directories(extension + "/resources"))
                MemoryFiles(scan, project, "codex:extension");
    }

    private static void QoderMemory(ImportScan scan)
    {
        foreach (string account in scan.Home.Directories("memories"))
        {
            MemoryFiles(scan, account + "/global", "qoder-memory:global");
            foreach (string project in scan.Home.Directories(account + "/projects"))
                MemoryFiles(scan, project, "qoder-memory:project");
        }
        foreach (string project in scan.Home.Directories("projects"))
            MemoryFiles(scan, project + "/memory", "project-memory");
    }

    private static void MemoryFiles(ImportScan scan, string root, string scope)
    {
        foreach (var file in scan.Home.Files(root, "", 8))
        {
            if (!file.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
            string relative = file.Path[(root.Length + 1)..];
            var parts = relative.Split('/');
            if (parts.Any(part => part.StartsWith('.'))) continue;
            if (parts.Any(SensitiveName.IsMatch)) { scan.Warn(Sensitive); continue; }
            Markdown(scan, ImportKind.Memory, scope, file.Path, Leaf(file.Path));
        }
    }

    private static void Skills(ImportScan scan, string root, string scope, int depth)
    {
        foreach (var file in scan.Home.Files(root, "SKILL.md", depth))
        {
            if (Leaf(file.Path) != "SKILL.md" || file.Path.Split('/').Any(part => part.StartsWith('.'))) continue;
            string directory = file.Path[..file.Path.LastIndexOf('/')];
            Markdown(scan, ImportKind.Skill, scope, file.Path, Leaf(directory));
        }
    }

    private static void Markdown(ImportScan scan, ImportKind kind, string scope, string path, string name)
    {
        scan.Token.ThrowIfCancellationRequested();
        if (!Label(name) || SensitiveName.IsMatch(name))
        {
            scan.Warn(Sensitive);
            return;
        }
        var content = scan.Home.Text(path);
        if (string.IsNullOrWhiteSpace(content)) return;
        if (Secret.IsMatch(content) || ActiveContent.IsMatch(content))
        {
            scan.Warn(Sensitive);
            return;
        }
        // Keep identity stable across edits and avoid storing source roots, account names and project paths.
        scan.Add(new Draft(kind, $"{scope}:{ImportScan.Digest(path)}", name, content));
    }

    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static bool Label(string? name) =>
        name is { Length: > 0 and <= 200 } && name.Trim() == name && name.Any(char.IsLetterOrDigit) &&
        name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.') && !Secret.IsMatch(name);

    private static bool Identifier(string name) =>
        name.Length <= 128 && Label(name) && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        !name.EndsWith('.') && !name.Contains("..", StringComparison.Ordinal);
}
