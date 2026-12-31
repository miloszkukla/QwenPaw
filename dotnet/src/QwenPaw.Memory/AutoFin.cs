using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static QwenPaw.Memory.MemoryMarkdown;
using static QwenPaw.Memory.ResourceSource;
using static QwenPaw.Memory.ResourceText;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private sealed record News(string Id, DateTimeOffset Published, string Title, string Text, string[] Topics);

    private async Task<AutoResourceReport> FinanceAsync(DateOnly day, DateTimeOffset now, AutoResourceOptions options,
        string[] topics, ResourceSource source, CancellationToken token)
    {
        const AutoResourceKind kind = AutoResourceKind.AutoFin;
        string path = FinancePath(day);
        var previous = await PreviousResourceAsync(path, token).ConfigureAwait(false);
        if (topics.Length == 0) topics = ["黄金", "机器人", "半导体"];
        var items = await NewsAsync(now, options.WindowHours, topics, source, token).ConfigureAwait(false);
        if (items.Length == 0)
            return new(kind, day, true, previous.Original?.Path, [], [], "No relevant news was found.");

        // Historical context is selected locally. No previous note or workspace content is sent to CLS or a model.
        var history = await FinanceHistoryAsync(day, topics, options.HistoryDays, token).ConfigureAwait(false);
        string input = Fingerprint(new { items, topics, options.WindowHours, options.UseSummarizer, history });
        if (!options.Force && previous.Receipt?.Input == input)
        {
            await RebuildDayAsync(day, token).ConfigureAwait(false);
            return new(kind, day, true, path, [], previous.Receipt.Evidence, "The same evidence is already saved.");
        }

        var body = new StringBuilder("仅作资讯梳理，未经独立核实，不含实时行情或投资建议。\n\n");
        body.Append($"关注主题为 {string.Join("、", topics)}。\n\n");
        body.Append($"本期选取最近 {options.WindowHours.ToString("0.##", CultureInfo.InvariantCulture)} 小时内的 " +
            $"{items.Length} 条相关电报，时间均为北京时间。\n\n");
        if (options.UseSummarizer)
        {
            string evidence = string.Join("\n", items.Select(n => $"{n.Title} {Clip(n.Text, 300)}"));
            string summary = await ResourceSummaryAsync("用简体中文归纳新闻的主要事件，区分事实与不确定信息。" +
                "不要推断行情、预测收益或提供投资建议。", evidence, token).ConfigureAwait(false);
            body.Append($"## 模型摘要\n\n> {summary}\n\n");
        }
        var references = new List<ResourceEvidence>();
        body.Append("## 相关事件\n");
        foreach (var item in items)
        {
            string time = item.Published.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            string url = $"{Cls}/detail/{item.Id}";
            body.Append($"\n### {time} · {string.Join("、", item.Topics)}\n\n> {item.Title}\n\n");
            if (item.Text.Length > 0 && item.Text != item.Title)
                body.Append($"> {Clip(item.Text, 800)}\n\n");
            body.Append($"- [CLS {item.Id}]({url})\n");
            references.Add(new(item.Id, item.Title, url,
                Fingerprint(new { item.Id, item.Published, item.Title, item.Text }), path,
                PublishedAt: item.Published, CatalogUrl: $"{Cls}/telegraph"));
        }
        if (history.Length > 0)
        {
            body.Append("\n## 过往记录\n\n");
            foreach (string link in history) body.Append($"- [[{link}]]\n");
        }
        var changes = new List<MemoryDocument>();
        await SaveResourceAsync(previous,
            FrontMatter($"财经简报 · {DateKey(day)}", "财联社电报与相关的历史记录。", "kind: auto-fin\ntags: [auto-fin]"),
            body.ToString(), new(path, input, references.ToArray()), changes, token).ConfigureAwait(false);
        await RebuildDayAsync(day, token).ConfigureAwait(false);
        return new(kind, day, false, path, changes, references);
    }

    private async Task<string[]> FinanceHistoryAsync(DateOnly day, string[] topics, int days, CancellationToken token)
    {
        if (days == 0) return [];
        bool Include(string path) => path.Length <= 240 &&
            Regex.IsMatch(path, @"\A[\p{L}\p{N}._/-]+\z", RegexOptions.NonBacktracking) &&
            (HistoricalDay(path, day, days) || path.StartsWith("digest/", StringComparison.Ordinal));
        var local = new MemoryService(workspace, timeZone: timeZone);
        string query = string.Join(" ", topics.SelectMany(TopicAliases));
        var hits = await local.SearchScopedAsync(query, 12, null, Include, token).ConfigureAwait(false);
        return hits.Select(hit => hit.Path).Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }

    private static string[] TopicAliases(string topic) => topic.ToLowerInvariant() switch
    {
        "gold" or "黄金" => ["黄金", "gold"],
        "robot" or "robotics" or "机器人" => ["机器人", "robot"],
        "semiconductor" or "semiconductors" or "半导体" => ["半导体", "semiconductor"],
        "ai" or "人工智能" => ["人工智能", "AI"],
        _ => [topic]
    };

    private static async Task<News[]> NewsAsync(DateTimeOffset now, double hours, string[] topics,
        ResourceSource source, CancellationToken token)
    {
        long end = now.ToUnixTimeSeconds();
        long cutoff = now.AddHours(-hours).ToUnixTimeSeconds();
        long cursor = end;
        var found = new Dictionary<string, News>(StringComparer.Ordinal);
        var aliases = topics.ToDictionary(t => t, TopicAliases, StringComparer.Ordinal);
        while (true)
        {
            using var page = await source.JsonAsync(ClsPage(cursor), token).ConfigureAwait(false);
            var root = page.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Number(root, "errno", out long error) || error != 0 ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("roll_data", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                rows.GetArrayLength() is 0 or > 50)
                throw new InvalidDataException("CLS returned an invalid or incomplete page.");

            long oldest = cursor;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object || !Number(row, "ctime", out long time) || time <= 0 ||
                    !Number(row, "id", out long value) || value <= 0) continue;
                oldest = Math.Min(oldest, time);
                string id = value.ToString(CultureInfo.InvariantCulture);
                if (time < cutoff || time > end || found.ContainsKey(id)) continue;

                string title = Plain(row, "title", 180);
                string text = Plain(row, "content", 3000);
                if (text.Length == 0) text = Plain(row, "brief", 3000);
                if (title.Length == 0) title = Clip(text, 180);
                string[] matches = topics.Where(t => aliases[t].Any(alias =>
                    title.Contains(alias, StringComparison.OrdinalIgnoreCase) ||
                    text.Contains(alias, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (matches.Length > 0)
                    found.Add(id, new(id, DateTimeOffset.FromUnixTimeSeconds(time).ToOffset(TimeSpan.FromHours(8)),
                        title, text, matches));
            }
            if (oldest >= cursor)
                throw new InvalidDataException("CLS pagination stopped before reaching the time window.");
            if (oldest <= cutoff) break;
            cursor = oldest;
        }
        return found.Values.OrderByDescending(n => n.Published).ThenBy(n => n.Id, StringComparer.Ordinal)
            .Take(50).ToArray();
    }

    private static bool Number(JsonElement row, string key, out long value)
    {
        value = 0;
        return row.TryGetProperty(key, out var item) &&
            (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value) ||
             item.ValueKind == JsonValueKind.String &&
             long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out value));
    }

    private static string ClsPage(long cursor)
    {
        // CLS's public feed requires this non-secret request checksum for protocol compatibility.
        string query = FormattableString.Invariant(
            $"app=CailianpressWeb&last_time={cursor}&os=web&refresh_type=1&rn=50&sv=8.7.9");
        string digest = Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes(query)));
        string checksum = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes(digest)));
        return $"{Cls}/v1/roll/get_roll_list?{query}&sign={checksum}";
    }
}
