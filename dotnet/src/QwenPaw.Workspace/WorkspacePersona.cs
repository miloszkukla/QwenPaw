using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace;

/// <summary>A null selection uses upstream defaults. An empty selection disables workspace prompt files.</summary>
public sealed record WorkspacePersonaOptions(IReadOnlyList<string>? Files = null, bool HeartbeatEnabled = false,
    bool Onboarding = false, string Language = "en");

public sealed partial class WorkspaceService
{
    public const int MaxPersonaFiles = 32;
    public const int MaxPersonaFileBytes = 512 * 1024;
    public const int MaxPersonaCharacters = 16_000;
    private const int MaxPersonaFileCharacters = 4_000;
    private WorkspacePersonaOptions persona = new();
    private volatile bool automaticMemory = true;

    public static IReadOnlyList<string> DefaultPersonaFiles { get; } =
        Array.AsReadOnly(new[] { "AGENTS.md", "SOUL.md", "PROFILE.md" });

    /// <summary>The host persists settings per agent. A snapshot is taken before each prompt is built.</summary>
    public WorkspacePersonaOptions Persona
    {
        get => Volatile.Read(ref persona);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Volatile.Write(ref persona, value with
            {
                Files = value.Files == null ? null : Array.AsReadOnly(PersonaNames(value.Files)),
                Language = TemplateLanguage(value.Language)
            });
        }
    }

    /// <summary>Controls implicit MEMORY.md and matching daily notes. Explicitly selected files are independent.</summary>
    public bool AutomaticMemory
    {
        get => automaticMemory;
        set => automaticMemory = value;
    }

    private static string[] PersonaNames(IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count > MaxPersonaFiles)
            throw new ArgumentException($"Select at most {MaxPersonaFiles} workspace documents.");
        var selected = new string[files.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < selected.Length; i++)
        {
            string name = files[i];
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || !WorkspacePath.AllowedName(name) ||
                !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(['\u2028', '\u2029']) >= 0 ||
                WorkspaceText.ContainsCredentials(name) || name.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069') ||
                name.Equals(BootstrapFile, StringComparison.OrdinalIgnoreCase) || !seen.Add(name.Normalize()))
                throw new ArgumentException("Select distinct Markdown files at the workspace root. Enable onboarding separately.");
            selected[i] = name;
        }
        return selected;
    }

    private string ReadPersonaFile(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var call = new ToolCall("persona", "read_file", JsonSerializer.Serialize(new { file_path = name }));
        if (InspectTool(call).Decision == WorkspaceGuardDecision.Deny)
            throw new UnauthorizedAccessException("The selected document is blocked by workspace policy.");
        return ReadText(name, token, MaxPersonaFileBytes);
    }

    /// <summary>Validate the current files before accepting a new host selection. Loading repeats all guards.</summary>
    public string[] ValidatePersonaFiles(IReadOnlyList<string> files)
    {
        var selected = PersonaNames(files);
        foreach (var name in selected) ReadPersonaFile(name, default);
        return selected;
    }

    /// <summary>Safe root-level Markdown candidates in the upstream picker's most-recent-first order.</summary>
    public IReadOnlyList<WorkspaceEntry> ListPersonaFiles()
    {
        var candidates = new List<WorkspaceEntry>();
        long remaining = 16 * 1024 * 1024;
        foreach (var file in ListFiles().Where(f => !f.IsDirectory && f.Size <= MaxPersonaFileBytes &&
            f.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.ModifiedAt).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            if (candidates.Count >= 256 || file.Size > remaining) break;
            remaining -= file.Size;
            try
            {
                ValidatePersonaFiles([file.Name]);
                candidates.Add(file);
            }
            catch (Exception ex) when (Unavailable(ex) || ex is ArgumentException) { }
        }
        return candidates;
    }

    public Task<string> BuildPersonaAsync(CancellationToken cancellationToken = default)
    {
        var options = Persona;
        return Task.Run(() => BuildPersona(options, cancellationToken), cancellationToken);
    }

    private static string PersonaBody(string markdown)
    {
        string body = markdown.Trim().ReplaceLineEndings("\n");
        if (!body.StartsWith("---\n", StringComparison.Ordinal)) return body;
        int offset = 4;
        while (offset < body.Length)
        {
            int end = body.IndexOf('\n', offset);
            if (end < 0) end = body.Length;
            if (body.AsSpan(offset, end - offset).TrimEnd().SequenceEqual("---"))
                return body[end..].Trim();
            offset = end + 1;
        }
        return body;
    }

    private static string Section(string text, string name, bool enabled)
    {
        string start = $"<!-- {name}:start -->";
        string end = $"<!-- {name}:end -->";
        if (enabled) return text.Replace(start, "").Replace(end, "").Trim();
        if (!text.Contains("<!-- ", StringComparison.Ordinal)) return text.Trim();

        // Handle nested blocks in one pass. An unmatched opening marker hides the remaining text.
        var output = new StringBuilder();
        int offset = 0, depth = 0, copied = 0;
        while ((offset = text.IndexOf("<!-- ", offset, StringComparison.Ordinal)) >= 0)
        {
            bool opening = text.AsSpan(offset).StartsWith(start, StringComparison.Ordinal);
            if (!opening && !text.AsSpan(offset).StartsWith(end, StringComparison.Ordinal))
            {
                offset += 5;
                continue;
            }
            if (depth == 0) output.Append(text.AsSpan(copied, offset - copied));
            if (opening) depth++;
            else if (depth > 0) depth--;
            offset += opening ? start.Length : end.Length;
            copied = offset;
        }
        if (depth == 0) output.Append(text.AsSpan(copied));
        return output.ToString().Trim();
    }

    private static string OnboardingText(string body, string language)
    {
        // The upstream template ends with a deletion instruction. The native host owns completion.
        string? source = TemplateLanguages.FirstOrDefault(code => body == PersonaBody(Template(code, BootstrapFile)));
        if (source != null)
        {
            language = source;
            int finish = body.LastIndexOf("\n## ", StringComparison.Ordinal);
            if (finish >= 0) body = body[..finish].TrimEnd();
        }
        string guidance = language switch
        {
            "zh" => "引导设置为可选。用户可以跳过。写入文件前需获得批准。保留 BOOTSTRAP.md，由应用管理引导状态。",
            "ru" => "Настройку можно пропустить. Изменения файлов требуют одобрения. Сохраните BOOTSTRAP.md. Завершением настройки управляет приложение.",
            _ => "Setup is optional. Respect a request to skip. Obtain approval for file changes. Keep BOOTSTRAP.md. The app handles completion."
        };
        return guidance + "\n\n" + body;
    }

    private string BuildPersona(WorkspacePersonaOptions options, CancellationToken token)
    {
        var text = new StringBuilder();
        IEnumerable<string> selected = options.Files ?? DefaultPersonaFiles;
        if (options.Onboarding) selected = selected.Prepend(BootstrapFile);
        foreach (string name in selected)
        {
            token.ThrowIfCancellationRequested();
            string body;
            try { body = PersonaBody(ReadPersonaFile(name, token)); }
            catch (Exception ex) when (Unavailable(ex)) { continue; }
            if (body.Length == 0) continue;
            if (name.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase))
            {
                body = Section(body, "heartbeat", options.HeartbeatEnabled);
                body = Section(body, "memory", false);
            }
            else if (name == BootstrapFile) body = OnboardingText(body, options.Language);
            if (body.Length == 0) continue;

            string heading = (text.Length == 0 ? "" : "\n\n") + $"# {name}\n\n";
            int available = Math.Min(MaxPersonaFileCharacters, MaxPersonaCharacters - text.Length - heading.Length);
            if (available < 32) break;
            text.Append(heading).Append(Clip(body, available));
        }
        return text.ToString();
    }
}
