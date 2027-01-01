using System.Text;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public delegate Task<string> GenerateSummary(string prompt, CancellationToken token);

/// <summary>Validated task state with code-owned provenance. Exact evidence stays in SQLite.</summary>
public sealed partial record ContinuationSummary(long Lo, long Hi, string Markdown, bool Stale = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Imported { get; init; }

    private static readonly string[] Headings =
        ["## Active Task", "## Current State", "## Constraints", "## Decisions", "## Open Work"];

    [GeneratedRegex("""(?is)-----BEGIN [A-Z ]*PRIVATE KEY-----.*?-----END [A-Z ]*PRIVATE KEY-----|\bBearer\s+[a-z0-9._~+/-]{12,}|\b(?:api[_-]?key|access[_-]?token|auth[_-]?token|token|password|passwd|client[_-]?secret)\b["']?\s*[:=]\s*['"]?[^\s'",;]{6,}|\b(?:sk|pk)-[a-z0-9_-]{12,}|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\b(?:gh[pousr]|github_pat)_[a-z0-9_]{20,}\b|[a-z][a-z0-9+.-]*://[^\s:/]+:[^\s/@]+@""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Secrets();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b|\b(?=[0-9a-fA-F]{7,40}\b)(?=[0-9a-fA-F]*[a-fA-F])(?=[0-9a-fA-F]*\d)[0-9a-fA-F]+\b|\b(?:HTTP\s*)?[45]\d\d\b|\b[A-Z]\d{3,5}\b|\b[A-Z][A-Z0-9_]*-\d+\b|(?<!\w)#[1-9]\d*\b|\b[A-Za-z_][A-Za-z0-9_.]*\(\)|\bv?\d+\.\d+(?:\.\d+)?(?:[-+][\w.-]+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex Identifiers();

    public static string Redact(string text) => Secrets().Replace(text, "[redacted]");

    public string Describe() =>
        $"[archived task state{(Imported ? " · imported" : "")}{(Stale ? " · stale" : "")}] Covered seq {Lo}-{Hi}\n{Markdown}";

    public static string? CheckStructure(string markdown, ITokenCounter counter) =>
        CheckStructure(markdown, counter, chinese: false);

    private static string? CheckStructure(string markdown, ITokenCounter counter, bool chinese)
    {
        if (string.IsNullOrWhiteSpace(markdown) || markdown.Length > 32_000 || counter.Count(markdown) > 4000)
            return chinese ? "请提供非空摘要，最多 4000 tokens。" : "Return a nonempty summary no longer than 4000 tokens.";
        if (Secrets().IsMatch(markdown)) return chinese ? "删除所有凭据值。" : "Remove all credential values.";
        if (Regex.IsMatch(markdown, @"\[(?:seq|file|artifact):|</?system-info>|^~~~|^\x60{3}", RegexOptions.Multiline))
            return chinese ? "请去掉代码围栏、来源链接和外层标签。" : "Omit fences, provenance and markup wrappers.";
        var section = -1;
        var task = false;
        var status = false;
        var populated = false;
        var none = false;
        var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#'))
            {
                if (section > 0 && !populated) return chinese ? "空白章节请填 (none)。" : "Use (none) for an empty section.";
                if (++section >= Headings.Length || line != Headings[section])
                    return chinese ? "按指定顺序使用五个固定的英文标题。" : "Use exactly the five requested headings in order.";
                populated = none = false;
                continue;
            }
            if (section < 0) return chinese ? "请以 ## Active Task 开头。" : "Begin with the Active Task heading.";
            if (section == 0)
            {
                if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase))
                {
                    if (status || line[7..].Trim() is not ("in_progress" or "completed" or "blocked" or "unknown"))
                        return chinese ? "请填写一个有效的 Status 值。" : "Use one valid Status value.";
                    status = true;
                }
                else task |= line.TrimStart('-', '*', ' ').Length != 0;
                continue;
            }
            bool bullet = line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal);
            string value = bullet ? line[2..].Trim() : line;
            bool placeholder = value.Equals("(none)", StringComparison.OrdinalIgnoreCase);
            if (none || populated && placeholder)
                return chinese ? "空白章节只能单独填写 (none)。" : "Use (none) by itself in an empty section.";
            populated = true;
            if (placeholder)
            {
                none = true;
                continue;
            }
            if (!bullet || value.Length == 0)
                return chinese ? "每条事实单独列为一项，空白章节请填 (none)。" : "Use a bullet for each fact or (none) for an empty section.";
            if (value.StartsWith("##", StringComparison.Ordinal))
                return chinese ? "请去掉额外的标题。" : "Omit additional headings.";
            if (!items.Add(Whitespace().Replace(value, " ")))
                return chinese ? "删除重复的状态条目。" : "Remove duplicate state items.";
            if (items.Count > 100) return chinese ? "最多保留 100 条事实。" : "Keep at most 100 facts.";
        }
        if (section != 4 || !task || !status)
            return chinese ? "请写明任务、状态，并保留全部五个固定标题。" : "Include the task, status and all five headings.";
        if (!populated || items.Count == 0)
            return chinese ? "至少写一条事实，每个空白章节请填 (none)。" : "Include at least one fact. Use (none) for each empty section.";
        return null;
    }

    public static string? Validate(string markdown, string evidence, ITokenCounter counter) =>
        Validate(markdown, evidence, counter, chinese: false);

    private static string? Validate(string markdown, string evidence, ITokenCounter counter, bool chinese)
    {
        if (CheckStructure(markdown, counter, chinese) is { } issue) return issue;
        var known = Identifiers().Matches(evidence).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        if (Identifiers().Matches(markdown).Any(match => !known.Contains(match.Value)))
            return chinese ? "只使用证据中出现的准确标识符和数字。" : "Use only exact identifiers and numbers present in the evidence.";
        return null;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    private static string Excerpt(string text, int limit) =>
        Endpoints(Redact(Whitespace().Replace(text, " ").Trim()), limit);

    private static string Endpoints(string text, int limit)
    {
        const string omitted = " [… omitted …] ";
        if (text.Length <= limit) return text;
        if (limit <= omitted.Length + 1) return TextBounds.Clip(text, limit);
        int head = (limit - omitted.Length) / 2;
        int tail = text.Length - (limit - omitted.Length - head);
        if (char.IsHighSurrogate(text[head - 1])) head--;
        if (char.IsLowSurrogate(text[tail])) tail++;
        return string.Concat(text.AsSpan(0, head), omitted, text.AsSpan(tail));
    }

    private readonly record struct Entry(int Order, string Prefix, string Body)
    {
        public int Length => Prefix.Length + Body.Length;

        public Entry Fit(int budget) => budget >= Prefix.Length + 20
            ? this with { Body = Endpoints(Body, budget - Prefix.Length) }
            : new(Order, "", Endpoints(Prefix + Body, budget));
    }

    private sealed class SummaryEvidence
    {
        public readonly List<Entry> Essential = [];
        public readonly List<Entry> Supporting = [];
        public readonly List<Entry> Results = [];
    }

    private static SummaryEvidence Evidence(IReadOnlyList<HistoryRow> rows, CancellationToken token)
    {
        var entries = new SummaryEvidence();
        int order = 0;
        foreach (var (seq, msg) in rows)
        {
            token.ThrowIfCancellationRequested();
            var stamp = $"{seq} {msg.CreatedAt.UtcDateTime:O} {msg.Role}";
            foreach (var file in msg.Attachments ?? [])
            {
                var group = msg.IsRequest ? entries.Essential : msg.Role == Role.Tool ? entries.Results : entries.Supporting;
                group.Add(new(order++, $"{stamp} ", $"[attachment {Excerpt(file.Name, 256)} {Excerpt(file.MediaType, 128)}]"));
            }
            if (msg.Role == Role.Tool)
            {
                string state = msg.IsError ? "error" : "success";
                entries.Results.Add(new(order++, $"{stamp} tool_result state={state} name={Excerpt(msg.ToolName ?? "", 256)} " +
                    $"id={Excerpt(msg.ToolCallId ?? "", 256)} preview=", Excerpt(msg.Text, 600)));
                continue;
            }

            var body = msg.Role == Role.Assistant ? EvictionIndex.VisibleText(msg) : msg.Text;
            var text = Excerpt(body, msg.IsRequest ? 8000 : 2000);
            if (text.Length > 0)
                (msg.IsRequest ? entries.Essential : entries.Supporting).Add(new(order++, $"{stamp} text=", text));
            if (msg.Role == Role.Assistant && EvictionIndex.Headline(msg.Text) is { } label)
                entries.Essential.Add(new(order++, $"{stamp} headline ", Excerpt(label, 2000)));
            foreach (var call in msg.ToolCalls ?? [])
            {
                token.ThrowIfCancellationRequested();
                entries.Supporting.Add(new(order++, $"{stamp} tool_call name={Excerpt(call.Name, 256)} " +
                    $"id={Excerpt(call.Id, 256)} input=", Excerpt(call.Arguments, 600)));
            }
        }
        return entries;
    }

    private static string Render(SummaryEvidence entries, int limit)
    {
        var selected = new List<Entry>();
        // On small models a single long request could crowd out its entire outcome.
        // Reserve up to a third of the evidence budget for calls, replies and results.
        long other = entries.Supporting.Sum(e => (long)e.Length + 1) + entries.Results.Sum(e => (long)e.Length + 1);
        Fit(entries.Essential, limit - (int)Math.Min(other, limit / 3));
        int remaining = Math.Max(0, limit - selected.Sum(e => e.Length + 1));
        if (entries.Supporting.Count > 0 && entries.Results.Count > 0 && remaining > 0) remaining--;
        int toolBudget = (int)Math.Min(entries.Results.Sum(e => (long)e.Length + 1), remaining / 3);
        Fit(entries.Supporting, remaining - toolBudget);
        Fit(entries.Results, toolBudget);
        return string.Join('\n', selected.OrderBy(e => e.Order).Select(e => e.Prefix + e.Body));

        void Fit(List<Entry> records, int budget)
        {
            if (budget <= 0 || records.Count == 0) return;
            if (records.Sum(e => (long)e.Length + 1) <= budget)
            {
                selected.AddRange(records);
                return;
            }

            // Give each record a share. If even one character per record cannot fit,
            // sample across the entire span so the middle of a long task remains represented.
            int count = Math.Min(records.Count, (budget + 1) / 2);
            int share = Math.DivRem(budget - (count - 1), count, out int extra);
            for (int i = 0; i < count; i++)
            {
                int index = count == 1 ? records.Count - 1 : (int)Math.Round(i * (records.Count - 1d) / (count - 1));
                selected.Add(records[index].Fit(share + (i < extra ? 1 : 0)));
            }
        }
    }

    internal static async Task<ContinuationSummary?> UpdateAsync(ContinuationSummary? previous,
        IReadOnlyList<HistoryRow> rows, GenerateSummary? generate, ITokenCounter counter,
        int contextSize, TimeSpan timeout, string? focus, bool chinese, CancellationToken token)
    {
        var stale = previous is null ? null : previous with { Stale = true };
        if (generate is null || rows.Count == 0) return stale;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(timeout);
        try
        {
            var old = previous is null ? "(none)" : Redact(previous.Markdown);
            int outputLimit = Math.Clamp(contextSize / 4, 256, 4000);
            int budget = contextSize - outputLimit - Math.Clamp(contextSize / 50, 32, 1024);
            budget -= counter.Count(new ChatMessage(Role.System, SystemInstructions(chinese)));
            if (budget <= 0) return stale;
            var entries = Evidence(rows, lifetime.Token);
            string? feedback = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var intro = SummaryPrompt(chinese, previous != null, old, previous?.Lo ?? rows[0].Seq,
                    rows[^1].Seq, outputLimit, focus, feedback);
                // Reserve the reply and the safety allowance on the summary model.
                // Fit rendered evidence without re-reading or re-redacting large rows.
                if (counter.Count(new ChatMessage(Role.User, intro)) >= budget) return stale;
                string evidence = "";
                int low = 1, high = 80_000;
                while (low <= high)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    int limit = high == 80_000 ? high : low + (high - low) / 2;
                    var trial = Render(entries, limit);
                    if (counter.Count(new ChatMessage(Role.User, intro + "\n" + trial)) <= budget)
                    {
                        evidence = trial;
                        low = limit + 1;
                    }
                    else high = limit - 1;
                }
                if (evidence.Length == 0) return stale;
                lifetime.Token.ThrowIfCancellationRequested();
                var candidate = (await generate(intro + "\n" + evidence, lifetime.Token)
                    .WaitAsync(lifetime.Token).ConfigureAwait(false)).Trim();
                var issue = Validate(candidate, old + "\n" + evidence, counter, chinese);
                if (issue == null && counter.Count(candidate) > outputLimit)
                    issue = chinese ? $"摘要不得超过 {outputLimit} tokens。" : $"Keep the summary under {outputLimit} tokens.";
                if (issue == null) return new(previous?.Lo ?? rows[0].Seq, rows[^1].Seq, candidate);
                feedback = issue;
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Provider failures, timeouts and invalid output cannot remove an existing
            // source-backed summary or prevent a durable eviction.
        }
        token.ThrowIfCancellationRequested();
        return stale;
    }
}
