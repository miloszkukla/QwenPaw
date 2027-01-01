using System.Text.Json;

namespace QwenPaw.CloudPlans;

internal static class ProposalTables
{
    internal static readonly string[] Headers =
        ["资源类型", "资源用途", "规格", "地域", "数量", "计费方式", "时长", "原价", "优惠", "预估算费用"];
    private static readonly string[] Defaults = ["方案一", "方案二", "方案三", "方案四", "方案五"];
    private const int MaxProposals = 5, MaxRows = 64;

    internal static ResourceProposal[] Parse(JsonElement data, JsonElement? strategyNames, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] names = [];
        if (strategyNames is { ValueKind: not JsonValueKind.Null } encoded)
        {
            var labels = encoded.Decode();
            labels.Array("strategy_names", 1, MaxProposals);
            names = labels.EnumerateArray().Select(n => n.Read("strategy name", 80)).ToArray();
        }

        data = data.Decode();
        data.Array("data", 1, MaxProposals * (MaxRows + 1));
        data[0].Array("first row or proposal", 1, MaxRows + 1);
        List<ProposalRow[]> tables;
        if (data[0][0].ValueKind == JsonValueKind.Array)
        {
            data.Array("proposals", 1, MaxProposals);
            tables = data.EnumerateArray().Select(p => ReadRows(p, MaxRows + 1, token)).ToList();
        }
        else
        {
            var rows = ReadRows(data, MaxProposals * (MaxRows + 1), token);
            tables = Split(rows, names.Length);
        }

        if (tables.Count is < 1 or > MaxProposals || names.Length > 0 && names.Length != tables.Count)
            throw new ArgumentException("Supply one to five proposals with a matching strategy name for each.");
        var result = tables.Select((rows, i) => new ResourceProposal(
            names.Length > 0 ? names[i] : tables.Count == 1 ? "方案" : Defaults[i], rows)).ToArray();
        Validate(result);
        return result;
    }

    private static List<ProposalRow[]> Split(ProposalRow[] rows, int names)
    {
        List<ProposalRow[]> tables = [];
        if (rows.Count(r => r.IsTotal) >= 2)
        {
            int start = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                if (!rows[i].IsTotal) continue;
                tables.Add(rows[start..(i + 1)]);
                start = i + 1;
            }
            if (start != rows.Length)
                throw new ArgumentException("Use nested proposal tables for rows following the last total.");
        }
        else if (names >= 2 && rows.Length >= names * 2)
        {
            int chunk = (rows.Length + names - 1) / names;
            foreach (var group in rows.Chunk(chunk)) tables.Add(group);
        }
        else tables.Add(rows);
        return tables;
    }

    private static ProposalRow[] ReadRows(JsonElement value, int max, CancellationToken token)
    {
        value.Array("rows", 1, max);
        List<ProposalRow> rows = [];
        foreach (var item in value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            item.Array("resource row", Headers.Length, Headers.Length);
            var cells = item.EnumerateArray().Select(Cell).ToArray();
            if (Headers.Contains(cells[0].Text) || cells[0].Text.Equals("Resource type", StringComparison.OrdinalIgnoreCase))
                continue;
            rows.Add(new(cells));
        }
        return [.. rows];
    }

    private static ProposalCell Cell(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return new(value.Read("cell", 512, blank: true));
        value.Fields("text", "url");
        return new(value.Required("text").Read("cell text", 512, blank: true),
            value.TryGetProperty("url", out var url) && url.ValueKind != JsonValueKind.Null ? url.Read("cell URL", 2048) : null);
    }

    internal static void Validate(ResourceProposal[] proposals)
    {
        if (proposals is not { Length: > 0 and <= MaxProposals }) throw new ArgumentException("Invalid proposal count.");
        foreach (var proposal in proposals)
        {
            if (proposal?.Rows is not { Length: > 0 and <= MaxRows })
                throw new ArgumentException("Each proposal needs one to 64 rows.");
            PlanInput.Check(proposal.Name, "strategy name", 80);
            foreach (var row in proposal.Rows)
            {
                if (row?.Cells?.Length != Headers.Length) throw new ArgumentException("Each row needs ten cells.");
                foreach (var cell in row.Cells)
                {
                    PlanInput.Check(cell?.Text, "cell", 512, blank: true);
                    if (cell?.Url is not { } link) continue;
                    PlanInput.Check(link, "cell URL", 2048);
                    if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                        uri.Host.Length == 0 || uri.UserInfo.Length != 0 || link.Contains('\\') || link.Any(char.IsWhiteSpace))
                        throw new ArgumentException("Use an HTTPS reference without embedded credentials.");
                }
                if (string.IsNullOrWhiteSpace(row.Cells[0].Text))
                    throw new ArgumentException("Every row needs a resource type or total label.");
            }
            if (proposal.Rows[0].IsTotal || proposal.Rows.SkipLast(1).Any(r => r.IsTotal))
                throw new ArgumentException("A total must follow the resource rows at the end of its proposal.");
        }
    }
}
