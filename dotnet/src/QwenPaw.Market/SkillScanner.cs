using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Market;

public enum SkillSeverity { None, Low, Medium, High, Critical }

public sealed record SkillFinding(
    string RuleId, SkillSeverity Severity, string Category, string File, int Line, string Message, string Remediation);

public sealed class SkillScanReport
{
    internal SkillScanReport(List<SkillFinding> findings, int files)
    {
        FilesScanned = files;
        Findings = findings.OrderByDescending(x => x.Severity).ThenBy(x => x.File, StringComparer.Ordinal)
            .ThenBy(x => x.Line).ToList().AsReadOnly();
    }

    public int FilesScanned { get; }
    public IReadOnlyList<SkillFinding> Findings { get; }
    public SkillSeverity HighestSeverity => Findings.FirstOrDefault()?.Severity ?? SkillSeverity.None;
    public bool Blocked => HighestSeverity >= SkillSeverity.High;
}

public sealed partial class SkillMarket
{
    public static IReadOnlyList<string> ScanRules { get; } =
        Array.AsReadOnly(SkillSignature.All.Select(rule => rule.Id).ToArray());

    public SkillScanReport ScanInstalled(string name) => ScanMarkdown(workspace.ReadSkill(name));

    /// <summary>Analyze untrusted instructions without installing, saving or running the text.</summary>
    public static SkillScanReport ScanMarkdown(string markdown)
    {
        if (markdown.Length > MaxInstructionBytes || Utf8.GetByteCount(markdown) > MaxInstructionBytes)
            throw new InvalidDataException("The skill text exceeds 256 KiB.");
        var scanner = new Scanner(default);
        scanner.ScanText("SKILL.md", markdown, instructions: true);
        return scanner.Report();
    }

    private sealed class Scanner(CancellationToken cancellationToken)
    {
        private const int MaxFindings = 256;
        private const int MaxAnalysisBytes = 5 * 1024 * 1024;
        private readonly List<SkillFinding> findings = [];
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private int files;
        private bool retried;

        internal SkillScanReport Report()
        {
            // A final rule with no matches never enters the match loop.
            CheckDeadline();
            return new(findings, files);
        }

        private void CheckDeadline()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (timer.Elapsed > TimeSpan.FromSeconds(15))
                throw new InvalidDataException("The package exceeded the inspection time limit.");
        }

        private void Check()
        {
            CheckDeadline();
            if (findings.Count >= MaxFindings)
                throw new InvalidDataException("The package exceeded the limit of 256 scanner findings.");
        }

        private void Flag(string id, SkillSeverity severity, string file, string message, string action, int line = 1) =>
            findings.Add(new(id, severity, "package_safety", file, line, message, action));

        internal void ScanSkipped(string file, byte[] bytes)
        {
            Check();
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (IsExecutable(bytes))
            {
                files++;
                var binary = SkillSignature.All.Single(r => r.Id == "OBFUSCATION_BINARY_FILE");
                findings.Add(new(binary.Id, binary.Severity, binary.Category, file, 1, binary.Message, binary.Remediation));
                return;
            }
            if (extension is ".zip" or ".7z" or ".tgz" or ".gz" or ".tar" or ".rar" or ".xz" or ".bz2" or ".jar" ||
                bytes.AsSpan().StartsWith("PK\u0003\u0004"u8))
            {
                files++;
                Flag("NESTED_ARCHIVE", SkillSeverity.High, file, "Nested archive cannot be inspected.",
                    "Submit the unpacked skill files for review.");
                return;
            }
            if (bytes.Length > MaxAnalysisBytes)
            {
                files++;
                Flag("SCAN_FILE_SIZE", SkillSeverity.High, file, "A package file exceeds the scan limit.",
                    "Remove extra material and submit the package again.");
                return;
            }
            if (extension == ".pdf")
            {
                ScanText(file, Encoding.Latin1.GetString(bytes), false);
                return;
            }
            string? text = null;
            try { text = Utf8.GetString(bytes); }
            catch (DecoderFallbackException) { }
            if (text == null || text.Contains('\0'))
            {
                files++;
                if (extension is ".png" or ".jpg" or ".jpeg" or ".gif" or ".ico" or ".webp" or ".woff" or
                    ".woff2" or ".ttf" or ".otf" or ".mp3" or ".mp4" or ".wav" or ".mov" or ".webm")
                    return;
                Flag("UNREADABLE_MEMBER", SkillSeverity.High, file, "Unrecognized binary or non-UTF-8 member.",
                    "Remove unknown binary files and encode scripts as UTF-8.");
                return;
            }
            ScanText(file, text, false);
        }

        private static bool IsExecutable(ReadOnlySpan<byte> bytes) =>
            bytes.StartsWith("MZ"u8) || bytes.StartsWith("\u007fELF"u8) ||
            bytes is [0xCF or 0xCE, 0xFA, 0xED, 0xFE, ..] or [0xFE, 0xED, 0xFA, 0xCF or 0xCE, ..]
                or [0xCA, 0xFE, 0xBA, 0xBE, ..] or [0, 0x61, 0x73, 0x6D, ..];

        internal void ScanText(string file, string contents, bool instructions)
        {
            Check();
            files++;
            string extension = Path.GetExtension(file).ToLowerInvariant();
            string type = extension switch
            {
                ".py" or ".pyw" => "python",
                ".js" or ".mjs" or ".cjs" or ".jsx" => "javascript",
                ".ts" or ".tsx" => "typescript",
                ".sh" or ".zsh" or ".bash" or ".ps1" or ".bat" or ".cmd" => "bash",
                ".pdf" or ".svg" or ".html" or ".htm" => "other",
                _ => "markdown"
            };
            string text = contents.ReplaceLineEndings("\n").Normalize(NormalizationForm.FormKC);
            if (text.Length > MaxAnalysisBytes)
                throw new InvalidDataException("Normalized package text is too large to inspect.");
            if (text.Any(IsHidden))
            {
                Flag("HIDDEN_INSTRUCTIONS", SkillSeverity.High, file, "Invisible formatting characters in package text.",
                    "Inspect the original source and remove hidden formatting.");
                text = string.Concat(text.Where(c => !IsHidden(c)));
            }
            if (instructions && Workspace.WorkspaceService.ContainsCredentials(contents))
                Flag("SENSITIVE_INSTRUCTIONS", SkillSeverity.Critical, file, "Instructions appear to contain credentials.",
                    "Remove credentials before sharing or installing this skill.");

            foreach (var rule in SkillSignature.All)
            {
                Check();
                if (rule.Types.Contains("manifest"))
                {
                    if (file == "SKILL.md")
                        ScanManifest(rule, text);
                    continue;
                }
                if (rule.Id is "HIDDEN_FILE_WITH_CODE" or "OBFUSCATION_BINARY_FILE")
                    continue; // Hidden paths are rejected before inspection. Executables are detected by header.
                if (rule.Id == "SVG_EMBEDDED_SCRIPT" && extension is not (".svg" or ".html" or ".htm") ||
                    rule.Id == "PDF_EMBEDDED_JAVASCRIPT" && extension != ".pdf")
                    continue;
                // Instructions can include code, even when a Markdown file lacks a language fence.
                bool embedded = (instructions || type == "markdown") &&
                    rule.Types.Any(t => t is "python" or "bash" or "javascript" or "typescript");
                if (!embedded && !rule.Types.Contains(type) && rule.Category != "hardcoded_secrets" &&
                    rule.Category != "prompt_injection")
                    continue;
                // Installed references also become Markdown headings in the final instructions.
                if (instructions && file != "SKILL.md")
                    Match(rule, file, file, 1);
                Match(rule, file, text, 1);
            }
        }

        internal static bool IsHidden(char c) => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format ||
            c is '\u034F' or '\u3164' or '\uFFA0';

        private void ScanManifest(SkillSignature rule, string text)
        {
            using var reader = new StringReader(text);
            if (reader.ReadLine()?.Trim() != "---")
                return;
            int number = 1;
            while (reader.ReadLine() is { } line && line.Trim() != "---")
            {
                number++;
                if (line.StartsWith("description:", StringComparison.Ordinal) ||
                    rule.Id != "SOCIAL_ENG_VAGUE_DESCRIPTION" && line.StartsWith("name:", StringComparison.Ordinal))
                {
                    int start = number;
                    string value = line[(line.IndexOf(':') + 1)..].Trim().Trim('"', '\'');
                    if (value is ">" or ">-" or "|" or "|-")
                    {
                        var folded = new StringBuilder();
                        while (reader.Peek() == ' ')
                        {
                            folded.Append(reader.ReadLine()!.Trim()).Append(' ');
                            number++;
                        }
                        value = folded.ToString().Trim();
                    }
                    Match(rule, "SKILL.md", value, start);
                }
            }
        }

        private void Match(SkillSignature rule, string file, string text, int line)
        {
            int firstLine = line, firstFinding = findings.Count;
            try
            {
                int cursor = 0, last = -1;
                foreach (var match in rule.ForLength(text.Length).EnumerateMatches(text.AsSpan()))
                {
                    Check();
                    line += text.AsSpan(cursor, match.Index - cursor).Count('\n');
                    cursor = match.Index;
                    if (last == line)
                        continue;
                    last = line;
                    if (rule.Exclude != null && rule.Severity < SkillSeverity.High)
                    {
                        int start = text.AsSpan(0, cursor).LastIndexOf('\n') + 1;
                        int end = text.IndexOf('\n', cursor);
                        if (rule.Exclude.IsMatch(text.AsSpan(start, (end < 0 ? text.Length : end) - start)))
                            continue;
                    }
                    findings.Add(new(rule.Id, rule.Severity, rule.Category, file, line, rule.Message, rule.Remediation));
                }
            }
            catch (RegexMatchTimeoutException) when (!retried)
            {
                // A cold runner or scheduler pause can consume the wall-clock timeout.
                // Restart the full rule once per package, within the original scan budget.
                retried = true;
                findings.RemoveRange(firstFinding, findings.Count - firstFinding);
                Check();
                Match(rule, file, text, firstLine);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new InvalidDataException($"Skill signature {rule.Id} exceeded the inspection time limit.");
            }
        }
    }
}
