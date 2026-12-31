using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.RemoteMemory;

public sealed partial class RemoteMemoryService
{
    private async Task<List<Passage>> QueryAdbpgAsync(string query, int limit, double minimum, CancellationToken token)
    {
        var root = await _http.SendAsync(HttpMethod.Post, "v3/memories/search/", new
        {
            query,
            filters = new { agent_id = _state.Agent, user_id = _state.User },
            top_k = limit
        }, token).ConfigureAwait(false);
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty("results", out var items)) throw _http.InvalidResponse();
            root = items;
        }
        if (root.ValueKind != JsonValueKind.Array) throw _http.InvalidResponse();
        var results = new List<Passage>();
        foreach (var item in root.EnumerateArray().Take(limit))
        {
            if (_http.ReadText(item, "agent_id") is { } agent && agent != _state.Agent ||
                _http.ReadText(item, "user_id") is { } user && user != _state.User)
                throw _http.InvalidResponse();
            var text = _http.ReadText(item, "content") ?? _http.ReadText(item, "memory");
            double score = item.TryGetProperty("score", out var value) ? value.GetDouble() : 0;
            if (!double.IsFinite(score)) throw _http.InvalidResponse();
            if (string.IsNullOrEmpty(text) || score < minimum) continue;
            results.Add(new(FormattableString.Invariant($"(adbpg, score: {score:F2})"), text));
        }
        return results;
    }

    private async Task<SearchResult> SearchAdbpgAsync(string query, int limit, double minimum, WorkspaceService? local,
        int overhead, CancellationToken token)
    {
        List<Passage> items;
        string? warning = null;
        try { items = await QueryAdbpgAsync(query, limit, minimum, token).ConfigureAwait(false); }
        catch (Exception ex) when (IsServiceFailure(ex) && local != null)
        {
            warning = Diagnostic(ex);
            items = [];
        }

        if (local != null && items.Count < limit)
        {
            try
            {
                var files = await local.SearchMemoryAsync(query, 100, cancellationToken: token).ConfigureAwait(false);
                foreach (var hit in files)
                {
                    if (hit.Path != "MEMORY.md" && !hit.Path.StartsWith("memory/", StringComparison.Ordinal)) continue;
                    if (items.Count == limit) break;
                    _http.CheckText(hit.Path);
                    _http.CheckText(hit.Text);
                    items.Add(new($"(file: {hit.Path}, line {hit.Line})", hit.Text));
                }
            }
            catch (Exception ex) when (IsServiceFailure(ex))
            {
                warning ??= "Local Markdown memory search failed.";
            }
        }
        if (warning != null && items.Count == 0) throw new RemoteError(warning);
        string label = local == null ? "ADBPG" : "ADBPG and local memory files";
        return new(MemoryText.Render(label, items, _options.MaxContextBytes - overhead, 4096), warning);
    }

    private async Task<bool> SaveAdbpgAsync(SourceMessage[] batch, CancellationToken token)
    {
        string run = _state.Session(_state.User);
        string key = _state.ReceiptKey(run);
        using var guard = await _state.LockAsync(key, token).ConfigureAwait(false);
        var receipt = _state.Read(key);
        bool changed = false;
        foreach (var message in batch)
        {
            if (receipt.Completed.Contains(message.ReceiptId)) continue;
            await _http.SendAsync(HttpMethod.Post, "v3/memories/add/", new
            {
                agent_id = _state.Agent,
                user_id = _state.User,
                run_id = run,
                messages = new[] { new { role = "user", content = message.Content } }
            }, token, ignoreBody: true).ConfigureAwait(false);
            // Preserve each successful submission even when a later one in this window fails.
            receipt = receipt.Acknowledge([message.ReceiptId]);
            _state.Save(key, receipt);
            changed = true;
        }
        return changed;
    }
}
