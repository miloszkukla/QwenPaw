using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Decisions;

internal static class Disclosure
{
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Sensitive = new(
        @"password|passwd|(?:api|private|access|client|signing|encryption)[_-]?key|secret|token|authorization|" +
        @"credential|bearer\s+\S|basic\s+[a-z0-9+/=]{8,}|\.ssh|\.aws|\.gnupg|\.kube|\.env|\.netrc|\.npmrc|\.pypirc|" +
        @"\.bash_history|\.zsh_history|\.python_history|" +
        @"id_(?:rsa|dsa|ecdsa|ed25519)|-----BEGIN|sk-[a-z0-9_-]{16}|gh[pousr]_[a-z0-9]{20}|AKIA[0-9A-Z]{16}|" +
        @"github_pat_|xox[baprs]-|https?://[^\s/]+@",
        Flags);

    private static readonly Regex Opaque = new(@"[a-z0-9_=-]{32}", Flags);

    internal static bool Shareable(string text) => !Sensitive.IsMatch(text) &&
        !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));

    private static bool Identifier(string text, int limit) => text.Length > 0 && text.Length <= limit &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && Shareable(text) && !Opaque.IsMatch(text);

    // Argument values are never part of a compaction request. Only a narrow target can enter a tool review.
    internal static bool TryArguments(ToolCall call, out JsonElement arguments, out string[] names)
    {
        arguments = default;
        names = [];
        if (!Identifier(call.Name, 100) || call.Arguments is not { Length: > 0 and <= 262144 })
            return false;
        try
        {
            arguments = JsonElement.Parse(call.Arguments, SystemOne.Strict);
            if (arguments.ValueKind != JsonValueKind.Object || !ValidValues(arguments))
                return false;
            names = arguments.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();
            return names.Length <= 30;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool ValidValues(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var item in element.EnumerateObject())
                    if (!Identifier(item.Name, 60) || !ValidValues(item.Value))
                        return false;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (!ValidValues(item))
                        return false;
                break;
            case JsonValueKind.Number:
                return element.TryGetDouble(out var number) && double.IsFinite(number);
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
        return true;
    }

    internal static string? Target(string tool, JsonElement arguments, string? target, string? operation)
    {
        if (operation is { Length: > 0 } && !Identifier(operation, 100))
            return null;
        string? field = tool switch
        {
            "write_file" or "read_file" or "append_file" or "edit_file" or "delete_file" => "file_path",
            "glob_search" or "grep_search" or "list_files" or "create_directory" => "path",
            "save_skill" or "read_skill" => "name",
            "execute_shell_command" or "Bash" => "command",
            "web_fetch" or "browser" => "url",
            _ => null
        };
        if (field == null && (target == null || tool is "RunCode" or "run_code"))
            return null;
        if (field != null && arguments.TryGetProperty(field, out var item))
        {
            if (item.ValueKind != JsonValueKind.String || target != null && item.GetString() != target)
                return null;
            target = item.GetString();
        }
        if (string.IsNullOrWhiteSpace(target) || target.Length > 600 || !Shareable(target) || Opaque.IsMatch(target) ||
            target != target.Trim() || target.Any(char.IsControl) || target.Contains("history", StringComparison.OrdinalIgnoreCase))
            return null;
        if (field == "url")
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
                url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
                url.AbsolutePath != "/" || target.Contains('%') || target.Contains('@'))
                return null;
            return url.GetLeftPart(UriPartial.Authority);
        }
        if (field == "command")
        {
            string[] words = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words[0] is not ("ls" or "cat" or "head" or "tail" or "wc" or "pwd" or "touch" or "mkdir" or
                "rmdir" or "rm" or "mv" or "cp"))
                return null;
        }
        // Exclude arbitrary scripts, URLs, query strings, shell expansions and compound commands.
        return target.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '\\' or ' ') ? target : null;
    }
}
