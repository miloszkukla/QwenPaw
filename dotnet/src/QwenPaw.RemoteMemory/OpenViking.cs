using System.Text;
using System.Text.Json;

namespace QwenPaw.RemoteMemory;

public sealed partial class RemoteMemoryService
{
    private readonly SemaphoreSlim _identityGate = new(1, 1);
    private string? _session;
    private bool _ready;

    private async Task<string> VikingSessionAsync(CancellationToken token)
    {
        await _identityGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_session != null) return _session;
            var health = await _http.SendAsync(HttpMethod.Get, "health", null, token).ConfigureAwait(false);
            string? mode = _http.ReadText(health, "auth_mode");
            string? account = _http.ReadText(health, "account_id");
            string? user = _http.ReadText(health, "user_id");
            if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(user))
            {
                if (mode == "api_key" || _options.MemoryIsolation || mode is not ("none" or "anonymous"))
                    throw new RemoteError("OpenViking could not verify the configured account and user.");
                account = user = "default";
            }
            if (account.Length > 256 || user.Length > 256 || account.Contains('/') || user.Contains('/') ||
                account.Any(char.IsControl) || user.Any(char.IsControl)) throw _http.InvalidResponse();
            string identity = account + "/" + user;
            await _state.BindNamespaceAsync(identity, token).ConfigureAwait(false);
            return _session = _state.Session(identity);
        }
        finally { _identityGate.Release(); }
    }

    private async Task<SearchResult> RecallVikingAsync(string query, int overhead, CancellationToken token)
    {
        string prefix = MemoryText.Notice("OpenViking");
        int budget = Math.Min(4 * _options.RetrievalTokenBudget, _options.MaxContextBytes);
        int available = budget - overhead - Encoding.UTF8.GetByteCount(prefix);
        if (available / 4 < 64) return new("");
        string session = await VikingSessionAsync(token).ConfigureAwait(false);
        var result = await _http.SendAsync(HttpMethod.Post, "api/v1/search/search", new
        {
            query,
            context_type = "memory",
            session_id = session,
            limit = _options.MaxResults,
            mode = "context",
            query_expansion = "off",
            max_tokens = available / 4
        }, token).ConfigureAwait(false);
        string? text = _http.ReadText(result, "digest");
        if (string.IsNullOrEmpty(text)) text = _http.ReadText(result, "rendered");
        string clipped = MemoryText.Clip(text ?? "", available);
        return new(clipped.Length > 0 ? prefix + clipped : "");
    }

    private async Task<SearchResult> SearchVikingAsync(string query, int limit, CancellationToken token)
    {
        await VikingSessionAsync(token).ConfigureAwait(false);
        var result = await _http.SendAsync(HttpMethod.Post, "api/v1/search/search", new
        {
            query,
            target_uri = "viking://~/memories",
            context_type = "memory",
            limit,
            mode = "list"
        }, token).ConfigureAwait(false);
        if (!result.TryGetProperty("memories", out var memories) || memories.ValueKind != JsonValueKind.Array)
            throw _http.InvalidResponse();
        var items = new List<Passage>();
        foreach (var item in memories.EnumerateArray().Take(limit))
        {
            string uri = _http.ReadText(item, "uri") ?? "";
            string? text = _http.ReadText(item, "abstract");
            if (string.IsNullOrEmpty(text)) text = _http.ReadText(item, "content");
            if (string.IsNullOrEmpty(text)) text = _http.ReadText(item, "text");
            if (uri.Any(char.IsControl)) throw _http.InvalidResponse();
            if (string.IsNullOrEmpty(text))
            {
                if (uri.Length == 0) continue;
                text = uri;
                uri = "";
            }
            string label = uri.Length == 0 ? "OpenViking" : MemoryText.Clip(uri, 512);
            if (item.TryGetProperty("score", out var score) && score.ValueKind != JsonValueKind.Null)
            {
                double number = score.GetDouble();
                if (!double.IsFinite(number)) throw _http.InvalidResponse();
                label += FormattableString.Invariant($", score={number:F3}");
            }
            items.Add(new(label, text));
        }
        return new(MemoryText.Render("OpenViking", items, Math.Min(_options.MaxContextBytes, 8192), 2048));
    }

    private async Task PrepareVikingAsync(string session, CancellationToken token)
    {
        if (_ready) return;
        var policy = _options.CommitPolicy == OpenVikingCommitPolicy.Auto ? new
        {
            message_count_threshold = 20,
            idle_timeout_seconds = 300,
            keep_recent_count = 4,
            min_commit_interval_seconds = 60
        } : null;
        await _http.SendAsync(HttpMethod.Post, "api/v1/sessions",
            new { session_id = session, auto_commit_policy = policy }, token, allowConflict: true).ConfigureAwait(false);
        await _http.SendAsync(HttpMethod.Patch, $"api/v1/sessions/{session}/config",
            new { auto_commit_policy = policy }, token).ConfigureAwait(false);
        _ready = true;
    }

    private async Task<bool> SaveVikingAsync(SourceMessage[] batch, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await SaveVikingOnceAsync(batch, token).ConfigureAwait(false); }
            catch (RemoteError ex) when (ex.Transient && attempt < 2)
            {
                await _delay(TimeSpan.FromSeconds(attempt + 1), token).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> SaveVikingOnceAsync(SourceMessage[] batch, CancellationToken token)
    {
        string session = await VikingSessionAsync(token).ConfigureAwait(false);
        string key = _state.ReceiptKey(session);
        using var guard = await _state.LockAsync(key, token).ConfigureAwait(false);
        var receipt = _state.Read(key);
        var pending = batch.Where(m => !receipt.Completed.Contains(m.ReceiptId) && !receipt.Pending.Contains(m.ReceiptId))
            .ToArray();
        if (pending.Length == 0 && receipt.Pending.Length == 0) return false;
        await PrepareVikingAsync(session, token).ConfigureAwait(false);

        bool everyTurn = _options.CommitPolicy == OpenVikingCommitPolicy.EveryTurn;
        async Task FinishAsync()
        {
            if (everyTurn)
                await _http.SendAsync(HttpMethod.Post, $"api/v1/sessions/{session}/commit",
                    new { keep_recent_count = 0 }, token).ConfigureAwait(false);
            receipt = receipt.Acknowledge(receipt.Pending);
            _state.Save(key, receipt);
        }

        // Settle previously accepted messages before appending any new ones.
        if (receipt.Pending.Length > 0) await FinishAsync().ConfigureAwait(false);
        if (pending.Length == 0) return true;
        var payload = pending.Select(m => new
        {
            role = m.Role,
            content = m.Content,
            turn_id = m.TurnId,
            message_kind = m.Role == "user" ? "user_query" : "assistant_step",
            source_message_ids = new[] { m.Id }
        }).ToArray();
        await _http.SendAsync(HttpMethod.Post, $"api/v1/sessions/{session}/messages/batch",
            new { messages = payload }, token).ConfigureAwait(false);
        receipt = receipt with { Pending = pending.Select(m => m.ReceiptId).ToArray() };
        // A failed commit may be retried after a process restart without another append.
        if (everyTurn) _state.Save(key, receipt);
        await FinishAsync().ConfigureAwait(false);
        return true;
    }
}
