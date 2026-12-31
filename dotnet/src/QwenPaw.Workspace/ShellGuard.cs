using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Workspace;

/// <summary>Defense in depth for the explicitly enabled shell. Static inspection cannot confine arbitrary programs.</summary>
internal static class ShellGuard
{
    private sealed record Rule(string Id, WorkspaceGuardSeverity Severity, string Message, Regex Test);

    private static Regex Match(string pattern) => new(pattern, RegexOptions.NonBacktracking |
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Rule[] Rules =
    [
        new("TOOL_CMD_FS_DESTRUCTION", WorkspaceGuardSeverity.Critical, "Raw disk operations are blocked.",
            Match(@"\b(mkfs|mke2fs|wipefs|diskpart|format-volume|clear-disk|initialize-disk)\b|\bdd\b[^;\n]*\bof\s*=\s*/dev/|>\s*/dev/(sd|vd|nvme|mmcblk)")),
        new("TOOL_CMD_SYSTEM_REBOOT", WorkspaceGuardSeverity.Critical, "System power operations are blocked.",
            Match(@"\b(shutdown|halt|poweroff|reboot|stop-computer|restart-computer)\b")),
        new("TOOL_CMD_PRIVILEGE_ESCALATION", WorkspaceGuardSeverity.Critical, "Elevation and account changes are blocked.",
            Match(@"\b(sudo|su|doas|pkexec|runas|useradd|usermod|passwd|setcap)\b")),
        new("TOOL_CMD_DOS_FORK_BOMB", WorkspaceGuardSeverity.Critical, "Mass process operations are blocked.",
            Match(@":\s*\(\s*\)\s*\{\s*:\s*\|\s*:\s*&|\bkill\s+(-9\s+)?-1\b")),
        new("TOOL_CMD_PIPE_TO_SHELL", WorkspaceGuardSeverity.Critical, "Downloading directly into an interpreter is blocked.",
            Match(@"\b(curl|wget|invoke-webrequest|invoke-restmethod)\b[^;\n]*\|\s*(/[\w/-]*/)?(bash|sh|zsh|dash|python3?|pwsh|iex|invoke-expression)\b")),
        new("TOOL_CMD_PROC_ENVIRON", WorkspaceGuardSeverity.Critical, "Process environment and credential access is blocked.",
            Match(@"/proc/[^/\s]+/(environ|mem)\b|/etc/(shadow|gshadow|sudoers)\b")),
        new("TOOL_CMD_REVERSE_SHELL", WorkspaceGuardSeverity.Critical, "Interactive network tunnels are blocked.",
            Match(@"/dev/(tcp|udp)/|\b(nc|ncat)\b[^;\n]*\s-e\b|\bsocat\b[^;\n]*exec:")),
        new("TOOL_CMD_SYSTEM_TAMPERING", WorkspaceGuardSeverity.Critical, "System configuration changes are blocked.",
            Match(@"\b(crontab|mount|umount|insmod|modprobe|regedit)\b")),
        new("TOOL_CMD_SERVICE_RESTART", WorkspaceGuardSeverity.Critical, "System service changes are blocked.",
            Match(@"\bsystemctl\s+(start|stop|restart|enable|disable)\b|\b(start|stop|restart)-service\b|\bservice\s+\S+\s+(start|stop|restart)\b")),
        new("TOOL_CMD_OFFICE_COM_AUTOMATION", WorkspaceGuardSeverity.Critical, "Office automation can affect open applications.",
            Match(@"\b(powerpoint|excel|word|outlook)\.application\b")),
        new("TOOL_CMD_IFS_INJECTION", WorkspaceGuardSeverity.Critical, "Shell field separator manipulation is blocked.",
            Match(@"\$\{?IFS\b")),
        new("TOOL_CMD_JQ_SYSTEM", WorkspaceGuardSeverity.Critical, "Inline shell evaluation in data filters is blocked.",
            Match(@"\bjq\b[^;\n]*\bsystem\s*\(")),
        new("TOOL_CMD_OBFUSCATED_EXEC", WorkspaceGuardSeverity.Critical, "Encoded execution is blocked.",
            Match(@"\b(powershell|pwsh)\b[^;\n]*\s-(enc|encodedcommand)\b|\bbase64\b[^;\n]*\|\s*(bash|sh|zsh|dash)\b")),
        new("TOOL_CMD_DANGEROUS_RM", WorkspaceGuardSeverity.High, "This command may remove files.",
            Match(@"\b(rm|rmdir|del|erase|remove-item|unlink|shred)\b")),
        new("TOOL_CMD_FIND_DELETE", WorkspaceGuardSeverity.High, "This search may remove multiple matching files.",
            Match(@"\bfind\b[^;\n]*\s-delete\b")),
        new("TOOL_CMD_JQ_FILE_FLAGS", WorkspaceGuardSeverity.High, "This data filter can read additional files.",
            Match(@"\bjq\b[^;\n]*\s(--rawfile|--slurpfile|--argfile|-f|--from-file|-L)\b")),
        new("TOOL_CMD_ZSH_DANGEROUS", WorkspaceGuardSeverity.High, "This command uses advanced shell modules.",
            Match(@"\b(zmodload|zsocket|ztcp|zsystem)\b")),
        new("TOOL_CMD_DANGEROUS_MV", WorkspaceGuardSeverity.High, "This command may move or overwrite files.",
            Match(@"\b(mv|move|move-item|rename-item|truncate)\b")),
        new("TOOL_CMD_UNSAFE_PERMISSIONS", WorkspaceGuardSeverity.High, "This command changes file permissions.",
            Match(@"\b(chmod|chown|chgrp|icacls|set-acl)\b")),
        new("TOOL_CMD_PROCESS_KILL", WorkspaceGuardSeverity.High, "This command may stop running processes.",
            Match(@"\b(kill|pkill|killall|taskkill|stop-process)\b")),
        new("TOOL_CMD_OUTBOUND_HTTP", WorkspaceGuardSeverity.High, "This command may communicate with another host.",
            Match(@"\b(curl|wget|ssh|scp|sftp|ftp|rsync|invoke-webrequest|invoke-restmethod)\b")),
        new("TOOL_CMD_OUTBOUND_MAIL", WorkspaceGuardSeverity.High, "Review email recipients and content before dispatch.",
            Match(@"\b(send-mailmessage|mailx|sendmail|mutt|mail)\b")),
        new("TOOL_CMD_INDIRECT_EXECUTION", WorkspaceGuardSeverity.Medium, "Review indirect shell evaluation carefully.",
            Match(@"\$\(|\x60|\beval\b|\b(bash|sh|zsh|dash|python3?|node)\s+-[ce]\b"))
    ];

    private static readonly Regex Segments = Match(@"[\s;|&<>()=,]+");
    private static readonly Regex Removal = Match(@"^(rm|rmdir|del|erase|rd|remove-item|unlink|shred|find)$");
    private static readonly Regex Recursive = Match(@"^(-[a-z]*r[a-z]*|--recursive|--no-preserve-root|-recurse|/s|-delete)$");

    internal static WorkspaceGuardResult Inspect(string command, Func<string, bool> protectedPath)
    {
        WorkspaceGuardResult Block(string id, string message) =>
            new(WorkspaceGuardDecision.Deny, [new(id, WorkspaceGuardSeverity.Critical, message)]);
        if (string.IsNullOrWhiteSpace(command) || command.Length > 16_000)
            return Block("INVALID_COMMAND", "Enter a command of at most 16,000 characters.");
        if (command.Any(c => c > 127 && char.IsWhiteSpace(c)))
            return Block("TOOL_CMD_UNICODE_WHITESPACE", "Unsupported Unicode whitespace in a command.");
        if (command.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            return Block("TOOL_CMD_CONTROL_CHARS", "Unsupported control characters in a command.");
        if (WorkspaceText.ContainsCredentials(command))
            return Block("CREDENTIAL_EXPOSURE", "Commands containing credentials are blocked.");
        try
        {
            string normalized = Normalize(command);
            var tokens = Segments.Split(normalized).Where(s => s.Length > 0).ToArray();
            if (tokens.Any(t => PrivatePath(t) || protectedPath(t)))
                return Block("FILE_GUARD", "Shell access to protected files is blocked.");
            if (tokens.Any(t => Removal.IsMatch(t.Split('/').Last())) &&
                (tokens.Any(t => Recursive.IsMatch(t)) || tokens.Any(t => t.Contains('*'))) &&
                tokens.Any(BroadTarget))
                return Block("SAFETY_CHECKS_DESTRUCTIVE_COMMAND", "Broad destructive operations are blocked.");
            var findings = new List<WorkspaceGuardFinding>();
            foreach (var rule in Rules)
            {
                if (!rule.Test.IsMatch(normalized)) continue;
                if (rule.Severity == WorkspaceGuardSeverity.Critical) return Block(rule.Id, rule.Message);
                findings.Add(new(rule.Id, rule.Severity, rule.Message));
            }
            return new(WorkspaceGuardDecision.RequireApproval, findings.AsReadOnly());
        }
        catch (RegexMatchTimeoutException)
        {
            return Block("GUARD_TIMEOUT", "The shell guard exceeded its time limit.");
        }
    }

    private static string Normalize(string command)
    {
        var result = new StringBuilder(command.Length);
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (c is '\'' or '"') continue;
            if (c == '\\' && i + 1 < command.Length)
            {
                if (command[i + 1] == '\r' && i + 2 < command.Length && command[i + 2] == '\n') { i += 2; continue; }
                if (command[i + 1] == '\n') { i++; continue; }
                if (!OperatingSystem.IsWindows() && char.IsAsciiLetter(command[i + 1])) continue;
            }
            result.Append(c == '\\' ? '/' : c);
        }
        return result.ToString();
    }

    private static bool PrivatePath(string token)
    {
        foreach (var part in token.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.StartsWith('-') || part.IndexOfAny(['$', '%', '*', '?', ':']) >= 0)
                continue;
            if (!WorkspacePath.AllowedName(part)) return true;
        }
        return false;
    }

    private static bool BroadTarget(string token)
    {
        if (token.Equals("/s", StringComparison.OrdinalIgnoreCase)) return false;
        return token is "." or ".." or "*" or "./*" || token.StartsWith('/') || token.StartsWith("../", StringComparison.Ordinal) ||
            token.StartsWith('~') || token.StartsWith('$') || token.StartsWith('%') ||
            token.Contains("/..", StringComparison.Ordinal) || token.Length >= 2 && token[1] == ':';
    }
}
