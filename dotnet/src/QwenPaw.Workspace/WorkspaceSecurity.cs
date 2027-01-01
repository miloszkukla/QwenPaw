using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Workspace;

public enum WorkspaceIsolation { None, Required }
public enum WorkspaceGuardDecision { Allow, RequireApproval, Deny }
public enum WorkspaceGuardSeverity { Medium, High, Critical }

public sealed record WorkspaceToolRule(string Id, string Tool, string Parameter, string Pattern);

/// <summary>Trusted host configuration. All file and tool rules are additive denials.</summary>
public sealed record WorkspaceSecurityOptions(
    WorkspaceIsolation Isolation = WorkspaceIsolation.None,
    IReadOnlyList<string>? ProtectedPaths = null,
    IReadOnlyList<string>? DeniedTools = null,
    IReadOnlyList<WorkspaceToolRule>? DenyRules = null);

public sealed record WorkspaceGuardFinding(string RuleId, WorkspaceGuardSeverity Severity, string Message);
public sealed record WorkspaceGuardResult(WorkspaceGuardDecision Decision, IReadOnlyList<WorkspaceGuardFinding> Findings);
public sealed record WorkspaceIsolationStatus(bool Available, string Detail);

public sealed partial class WorkspaceService
{
    private readonly Regex[] protectedPaths;
    private readonly HashSet<string> deniedTools;
    private readonly (WorkspaceToolRule Rule, Regex Pattern)[] denyRules;
    public WorkspaceIsolation Isolation { get; }

    public WorkspaceService(string root, bool allowShell, WorkspaceSecurityOptions? security)
    {
        security ??= new();
        if (!Enum.IsDefined(security.Isolation) || security.ProtectedPaths?.Count > 128 ||
            security.DeniedTools?.Count > 64 || security.DenyRules?.Count > 64)
            throw new ArgumentException("Invalid workspace protection policy.", nameof(security));
        Root = WorkspacePath.Initialize(root);
        this.allowShell = allowShell;
        Isolation = security.Isolation;
        protectedPaths = (security.ProtectedPaths ?? []).Select(ProtectedPattern).ToArray();
        var catalog = CreateTools(true, Isolation);
        deniedTools = (security.DeniedTools ?? []).ToHashSet(StringComparer.Ordinal);
        if (deniedTools.Any(name => !catalog.Any(tool => tool.Name == name)))
            throw new ArgumentException("Choose known workspace tools to deny.", nameof(security));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        denyRules = (security.DenyRules ?? []).Select(rule =>
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Length > 64 ||
                !rule.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') || !ids.Add(rule.Id) ||
                string.IsNullOrWhiteSpace(rule.Parameter) || string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length > 512)
                throw new ArgumentException("Use unique rule IDs and bounded nonempty patterns.", nameof(security));
            var definition = catalog.SingleOrDefault(tool => tool.Name == rule.Tool)
                ?? throw new ArgumentException("Unknown tool in a workspace deny rule.", nameof(security));
            using var schema = JsonDocument.Parse(definition.Schema);
            if (!schema.RootElement.GetProperty("properties").TryGetProperty(rule.Parameter, out _))
                throw new ArgumentException("Unknown tool parameter in a workspace deny rule.", nameof(security));
            try
            {
                return (rule, new Regex(rule.Pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase |
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
            {
                throw new ArgumentException("Use a supported non-backtracking rule expression.", nameof(security), ex);
            }
        }).ToArray();
        Tools = Array.AsReadOnly(catalog.Where(tool => (allowShell || tool.Name != "execute_shell_command") &&
            !deniedTools.Contains(tool.Name)).ToArray());
    }

    private Regex ProtectedPattern(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 4096 || path.Any(char.IsControl))
            throw new ArgumentException("Enter a bounded workspace path or glob.");
        if (Path.IsPathFullyQualified(path))
            path = Path.GetRelativePath(Root, path);
        string normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        if (normalized.StartsWith('/') || normalized.Contains(':') || parts.Length is 0 or > 100 ||
            parts.Any(x => x == ".." || x.EndsWith(' ') || x.EndsWith('.')))
            throw new ArgumentException("Protected paths must identify files or folders within this workspace.");
        return GlobPattern(string.Join('/', parts).Normalize(), ignoreCase: true);
    }

    public bool IsProtected(string relative)
    {
        if (protectedPaths.Length == 0 || relative == ".") return false;
        string path = relative.Normalize();
        while (true)
        {
            if (protectedPaths.Any(pattern => pattern.IsMatch(path))) return true;
            int slash = path.LastIndexOf('/');
            if (slash < 0) return false;
            path = path[..slash];
        }
    }

    private static WorkspaceGuardResult Deny(string id, string message) =>
        new(WorkspaceGuardDecision.Deny, [new(id, WorkspaceGuardSeverity.Critical, message)]);

    /// <summary>Preflight a workspace call without executing it or creating files. Findings omit argument values.</summary>
    public WorkspaceGuardResult InspectTool(ToolCall call) => InspectTool(call, policyOnly: false);

    /// <summary>Check file tool arguments and configured denials without resolving a workspace path.
    /// External project editors must enforce their own path and write protections.</summary>
    public WorkspaceGuardResult InspectFilePolicy(ToolCall call) =>
        call.Name is "list_files" or "read_file" or "write_file" or "edit_file"
            ? InspectTool(call, policyOnly: true)
            : Deny("TOOL_DISABLED", "Unsupported file operation.");

    private WorkspaceGuardResult InspectTool(ToolCall call, bool policyOnly)
    {
        ArgumentNullException.ThrowIfNull(call);
        var definition = Tools.FirstOrDefault(tool => tool.Name == call.Name);
        if (definition == null)
            return Deny("TOOL_DISABLED", "Unknown or disabled workspace tool.");
        if (call.Arguments == null || call.Arguments.Length > 2 * 1024 * 1024)
            return Deny("INVALID_ARGUMENTS", "Invalid workspace tool arguments.");
        try
        {
            using var document = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, MaxDepth = 8
            });
            return InspectArguments(definition, document.RootElement, policyOnly);
        }
        catch (JsonException)
        {
            return Deny("INVALID_ARGUMENTS", "Expected one JSON object with supported parameters.");
        }
    }

    private WorkspaceGuardResult InspectArguments(ToolDefinition definition, JsonElement args, bool policyOnly = false)
    {
        var invalid = Deny("INVALID_ARGUMENTS", "Use the supported tool parameters and required fields.");
        if (args.ValueKind != JsonValueKind.Object) return invalid;
        using var schema = JsonDocument.Parse(definition.Schema);
        var properties = schema.RootElement.GetProperty("properties");
        foreach (var parameter in args.EnumerateObject())
        {
            if (!properties.TryGetProperty(parameter.Name, out var property)) return invalid;
            if (parameter.Value.ValueKind == JsonValueKind.Null) continue;
            bool valid = property.GetProperty("type").GetString() switch
            {
                "string" => parameter.Value.ValueKind == JsonValueKind.String,
                "integer" => parameter.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
                    int.TryParse(parameter.Value.ToString(), System.Globalization.CultureInfo.InvariantCulture, out _),
                "number" => parameter.Value.ValueKind == JsonValueKind.Number && double.IsFinite(parameter.Value.GetDouble()),
                "boolean" => parameter.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "array" => parameter.Value.ValueKind == JsonValueKind.Array &&
                    parameter.Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
                _ => false
            };
            if (!valid) return invalid;
        }
        foreach (var required in schema.RootElement.GetProperty("required").EnumerateArray())
            if (!args.TryGetProperty(required.GetString()!, out var value) || value.ValueKind == JsonValueKind.Null)
                return invalid;
        try
        {
            foreach (var (rule, pattern) in denyRules)
            {
                if (rule.Tool != definition.Name || !args.TryGetProperty(rule.Parameter, out var value)) continue;
                bool matched = value.ValueKind == JsonValueKind.Array
                    ? value.EnumerateArray().Any(item => pattern.IsMatch(item.ToString()))
                    : pattern.IsMatch(value.ToString());
                if (matched) return Deny(rule.Id, "This action is blocked by a workspace rule.");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return Deny("GUARD_TIMEOUT", "The workspace rule evaluation exceeded its time limit.");
        }

        if (policyOnly) return new(WorkspaceGuardDecision.Allow, []);
        foreach (string key in new[] { "file_path", "path", "cwd" })
        {
            if (!args.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            try
            {
                using var checkedPath = new WorkspacePath(this, value.GetString()!);
            }
            catch (DirectoryNotFoundException) { } // Writers can create missing parents after approval.
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
                return Deny("FILE_GUARD", "The path is protected or outside this workspace.");
            }
        }
        if (definition.Name is "read_skill" or "save_skill")
        {
            var name = args.GetProperty("name").GetString()!;
            if (!SkillName.IsMatch(name) || !WorkspacePath.AllowedName(name))
                return invalid;
            if (IsProtected($"skills/{name}/SKILL.md"))
                return Deny("FILE_GUARD", "This skill is protected.");
        }
        if (definition.Name == "execute_shell_command")
        {
            if (Isolation == WorkspaceIsolation.None && protectedPaths.Length > 0)
                return Deny("ISOLATION_REQUIRED", "Configured file protection requires an isolated shell.");
            string cwd = args.TryGetProperty("cwd", out var folder) ? folder.GetString() ?? "." : ".";
            string prefix = string.Join('/', cwd.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part != "."));
            bool Protected(string path)
            {
                if (protectedPaths.Length == 0) return false;
                string relative = path.StartsWith("/workspace/", StringComparison.Ordinal)
                    ? path[11..] : prefix.Length == 0 ? path : prefix + "/" + path;
                return IsProtected(string.Join('/', relative.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Where(part => part != ".")));
            }
            return ShellGuard.Inspect(args.GetProperty("command").GetString()!, Protected);
        }
        return new(definition.RequiresApproval ? WorkspaceGuardDecision.RequireApproval : WorkspaceGuardDecision.Allow, []);
    }
}
