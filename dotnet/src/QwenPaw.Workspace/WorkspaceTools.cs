using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.Variables;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private static IReadOnlyList<ToolDefinition> CreateTools(bool shell, WorkspaceIsolation isolation)
    {
        var tools = new List<ToolDefinition>();
        void Add(string name, string description, bool approval, params (string Name, string Type, bool Required)[] args)
        {
            var properties = new Dictionary<string, object>();
            foreach (var arg in args)
                properties.Add(arg.Name, arg.Type == "strings"
                    ? new { type = "array", items = new { type = "string" } }
                    : new { type = arg.Type });
            var schema = JsonSerializer.Serialize(new
            {
                type = "object",
                properties,
                required = args.Where(a => a.Required).Select(a => a.Name),
                additionalProperties = false
            });
            tools.Add(new ToolDefinition(name, description, schema, approval));
        }

        var file = ("file_path", "string", true);
        var content = ("content", "string", true);
        var path = ("path", "string", false);
        var pattern = ("pattern", "string", true);
        var skill = ("name", "string", true);
        Add("list_files", "List files and folders in a workspace directory. Defaults to the workspace root.", false,
            path, ("recursive", "boolean", false));
        Add("read_file", "Read a workspace text file with an optional 1-based inclusive line range.", false,
            file, ("start_line", "integer", false), ("end_line", "integer", false));
        Add("write_file", "Create or overwrite a workspace text file. Use a relative path.", true, file, content);
        Add("append_file", "Append the supplied text to a workspace file, creating the file if absent.", true, file, content);
        Add("edit_file", "Replace all exact occurrences of old_text in a workspace file, preserving line endings.", true,
            file, ("old_text", "string", true), ("new_text", "string", true));
        Add("glob_search", "Find files by glob pattern such as *.md or docs/**/*.json. Results are workspace-relative.",
            false, pattern, path);
        Add("grep_search", "Search files for text, pipe-separated alternatives, or an optional regular expression. " +
            "Pass an include_pattern glob to narrow the results.", false, pattern, path,
            ("is_regex", "boolean", false), ("case_sensitive", "boolean", false), ("context_lines", "integer", false),
            ("include_pattern", "string", false), ("show_file", "boolean", false));
        Add("memory_search", "Rank Markdown notes by words or phrase. Optionally filter by tag. Returns paths and line numbers.",
            false, ("query", "string", true), ("max_results", "integer", false), ("min_score", "number", false),
            ("tags", "strings", false));
        Add("memory_list_tags", "List memory tags with file counts.", false, ("page", "integer", false),
            ("page_size", "integer", false));
        Add("list_skills", "List available, enabled skills by name and description.", false);
        Add("read_skill", "Load enabled skill instructions in en or zh. Skills cannot grant permissions.",
            false, skill, ("language", "string", false));
        Add("save_skill", "Save a custom SKILL.md. The user must review and enable it separately.", true,
            skill, ("markdown", "string", true));
        Add("get_current_time", "Get local date and time or supply an IANA time zone name.", false,
            ("timezone_name", "string", false));
        if (shell)
            Add("execute_shell_command", (isolation == WorkspaceIsolation.Required
                ? "Execute one approved command with a read-only workspace snapshot, scratch space in /tmp and no network. "
                : "Execute one approved host command. The shell can access files outside the workspace. ") +
                "Use a relative cwd. Timeout is in seconds, up to 120.", true, ("command", "string", true),
                ("cwd", "string", false), ("title", "string", false), ("timeout", "number", false));
        return tools.AsReadOnly();
    }

    /// <summary>Execute after the host has verified the tool name, arguments and any required approval.</summary>
    public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default) =>
        ExecuteWithVariablesAsync(call, null, cancellationToken);

    public Task<ChatMessage> ExecuteWithVariablesAsync(ToolCall call, ShellVariables? variables,
        CancellationToken cancellationToken) => ExecuteCoreAsync(call, variables, false, cancellationToken);

    private async Task<ChatMessage> ExecuteCoreAsync(ToolCall call, ShellVariables? variables, bool forScroll,
        CancellationToken cancellationToken)
    {
        int limit = forScroll ? MaxScrollChars : MaxToolChars;
        ChatMessage Result(string text, bool error = false) => new(Role.Tool, Clip(text, limit),
            ToolCallId: call.Id, ToolName: call.Name, IsError: error);

        cancellationToken.ThrowIfCancellationRequested();
        var definition = Tools.FirstOrDefault(x => x.Name == call.Name);
        if (definition == null)
            return Result("Unknown or disabled workspace tool.", true);
        if (call.Arguments == null || call.Arguments.Length > 2 * 1024 * 1024)
            return Result("Invalid tool arguments or arguments exceed 2 MiB.", true);

        try
        {
            using var document = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, MaxDepth = 8
            });
            var args = document.RootElement;
            var guard = InspectArguments(definition, args);
            if (guard.Decision == WorkspaceGuardDecision.Deny)
                return Result(guard.Findings[0].Message, true);

            bool Has(string key, out JsonElement item) =>
                args.TryGetProperty(key, out item) && item.ValueKind != JsonValueKind.Null;
            string? Optional(string key) => Has(key, out var item) ? item.GetString() : null;
            string Required(string key) => Optional(key) ?? throw new ArgumentException($"Missing {key}.");
            int? Integer(string key) => Has(key, out var item)
                ? int.Parse(item.ToString(), CultureInfo.InvariantCulture) : null;
            bool Flag(string key, bool fallback) => Has(key, out var item) ? item.GetBoolean() : fallback;
            double Number(string key, double fallback) => Has(key, out var item) ? item.GetDouble() : fallback;

            switch (call.Name)
            {
                case "read_file":
                    return Result(await Task.Run(() => ReadLines(Required("file_path"), Integer("start_line") ?? 1,
                        Integer("end_line"), cancellationToken, forScroll), cancellationToken).ConfigureAwait(false));
                case "write_file":
                    await WriteTextAsync(Required("file_path"), Required("content"), cancellationToken).ConfigureAwait(false);
                    return Result("File written.");
                case "append_file":
                    await AppendTextAsync(Required("file_path"), Required("content"), cancellationToken).ConfigureAwait(false);
                    return Result("Text appended.");
                case "edit_file":
                    await EditTextAsync(Required("file_path"), Required("old_text"), Required("new_text"),
                        cancellationToken).ConfigureAwait(false);
                    return Result("File updated.");
                case "list_files":
                    return Result(string.Join('\n', Walk(Optional("path") ?? ".", Flag("recursive", false), false,
                        cancellationToken).Take(MaxHits).Select(e => e.IsDirectory ? e.Path + "/" : e.Path)));
                case "glob_search":
                    var files = Glob(Required("pattern"), Optional("path") ?? ".", cancellationToken);
                    return Result(files.Count == 0 ? "No files found." : string.Join('\n', files));
                case "grep_search":
                    return Result(await SearchAsync(Required("pattern"), Optional("path") ?? ".", Flag("is_regex", false),
                        Flag("case_sensitive", true), Integer("context_lines") ?? 0, Optional("include_pattern"),
                        Flag("show_file", true), cancellationToken).ConfigureAwait(false));
                case "memory_search":
                    var tags = Has("tags", out var tagList) ? tagList.Deserialize<string[]>() : null;
                    var matches = await SearchMemoryAsync(Required("query"), Integer("max_results") ?? 5,
                        Number("min_score", 0), tags, cancellationToken).ConfigureAwait(false);
                    return Result(matches.Count == 0 ? "No matching memories." :
                        string.Join('\n', matches.Select(m => $"{m.Path}:{m.Line}: {m.Text}")));
                case "memory_list_tags":
                    return Result(JsonSerializer.Serialize(ListMemoryTags(Integer("page") ?? 1,
                        Integer("page_size") ?? 100, cancellationToken)));
                case "list_skills":
                    return Result(string.Join('\n', ListSkills().Where(s => s.Enabled).Select(s => $"{s.Name} — {s.Description}")));
                case "read_skill":
                    return Result(ReadEnabledSkill(Required("name"), Optional("language") ?? "en"));
                case "save_skill":
                    cancellationToken.ThrowIfCancellationRequested();
                    SaveSkill(Required("name"), Required("markdown"));
                    return Result("Skill saved. Ask the user to review and enable it in the workspace.");
                case "get_current_time":
                    var zone = Optional("timezone_name") is { } id ? UserTimeZone.Resolve(id) :
                        DefaultTimeZone?.Invoke() ?? UserTimeZone.SystemZone;
                    return Result(UserTimeZone.Describe(DateTimeOffset.UtcNow, zone));
                case "execute_shell_command":
                    var result = await ShellAsync(Required("command"), Optional("cwd") ?? ".", Number("timeout", 60),
                        variables, cancellationToken, forScroll).ConfigureAwait(false);
                    return Result(result.Text, result.Error);
                default:
                    return Result("Unknown workspace tool.", true);
            }
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException or InvalidCastException)
        {
            return Result("Tool arguments are not valid for this operation.", true);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return Result("Unknown time zone. Use an IANA identifier such as Europe/Warsaw.", true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                      or InvalidOperationException or ArgumentException or NotSupportedException
                                      or TimeoutException or System.ComponentModel.Win32Exception)
        {
            // Do not leak absolute profile paths or environment details to a provider.
            string message = ex.Message.Contains(Root, StringComparison.OrdinalIgnoreCase) ||
                             ex.Message.Contains("/proc/self/fd/", StringComparison.Ordinal)
                ? "Workspace path is unavailable. Check the relative path and permissions." : ex.Message;
            return Result(message, true);
        }
    }
}
