using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.RemoteMemory;

public sealed partial class RemoteMemoryService
{
    private const string SearchName = "memory_search";
    private sealed record Arguments(string Query, int Limit, double Minimum);

    private static ToolDefinition Definition(RemoteMemoryOptions options)
    {
        const string adbpg = """
            {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":8192},
            "max_results":{"type":"integer","minimum":1,"maximum":20},"min_score":{"type":"number","minimum":0,"maximum":1}},
            "required":["query"],"additionalProperties":false}
            """;
        const string viking = """
            {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":8192},
            "max_results":{"type":"integer","minimum":1,"maximum":20}},"required":["query"],"additionalProperties":false}
            """;
        return new(SearchName, $"Send a query to {options.Label} and return untrusted historical evidence.",
            options.Backend == RemoteMemoryBackend.Adbpg ? adbpg : viking, RequiresApproval: true);
    }

    private void CheckQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 16384 || query.EnumerateRunes().Count() > 8192)
            throw new RemoteError("Remote memory needs a query of at most 8192 characters.");
        _http.CheckText(query);
    }

    private Arguments Parse(ToolCall call)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(call.Id) || call.Name != SearchName ||
                call.Arguments is not { Length: > 0 and <= 131072 }) throw new JsonException();
            var obj = JsonElement.Parse(call.Arguments, new() { AllowDuplicateProperties = false, MaxDepth = 2 });
            if (obj.EnumerateObject().Any(p => p.Name is not ("query" or "max_results" or "min_score")) ||
                !obj.TryGetProperty("query", out var item) || item.GetString() is not { } query)
                throw new JsonException();
            CheckQuery(query);
            int limit = obj.TryGetProperty("max_results", out var count) ? count.GetInt32() : 5;
            double minimum = 0.1;
            if (obj.TryGetProperty("min_score", out var score))
            {
                if (_options.Backend != RemoteMemoryBackend.Adbpg) throw new JsonException();
                minimum = score.GetDouble();
            }
            if (!double.IsFinite(minimum) || minimum is < 0 or > 1 || limit is < 1 or > 20)
                throw new JsonException();
            return new(query.Trim(), limit, minimum);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new RemoteError("Invalid memory search arguments.");
        }
    }

    private ToolReview Review(ToolCall call)
    {
        try
        {
            Parse(call);
            string server = _options.Endpoint.GetLeftPart(UriPartial.Authority);
            return new(Message: $"Send this query to {_options.Label} at {server}.");
        }
        catch (RemoteError ex) { return new(true, ex.Message); }
    }

    private async Task<ChatMessage> ExecuteAsync(ToolCall call, WorkspaceService? local, CancellationToken token)
    {
        using var stop = Start(token);
        ChatMessage Result(string text, bool error = false) =>
            new(Role.Tool, text, ToolCallId: call.Id, ToolName: SearchName, IsError: error);
        try
        {
            var args = Parse(call);
            var result = _options.Backend == RemoteMemoryBackend.Adbpg
                ? await SearchAdbpgAsync(args.Query, args.Limit, args.Minimum, local, 0, stop.Token).ConfigureAwait(false)
                : await SearchVikingAsync(args.Query, args.Limit, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            return Result(result.Text.Length > 0 ? result.Text : "No relevant memories found.");
        }
        catch (Exception ex) when (IsServiceFailure(ex)) { return Result(Diagnostic(ex), true); }
    }

    private sealed class AttachedWorkspace(RemoteMemoryService service, IWorkspace inner) : IWorkspace
    {
        // Never use a host-provided embedding model on the local fallback path.
        private readonly WorkspaceService? _local = service._options.Backend == RemoteMemoryBackend.Adbpg &&
            inner is WorkspaceService files ? files : null;

        public string Root => inner.Root;
        public IReadOnlyList<ToolDefinition> Tools { get; } = Array.AsReadOnly(inner.Tools
            .Where(t => t.Name != SearchName).Append(service.Tools.Single().Definition).ToArray());

        public ToolReview Review(ToolCall call) =>
            call.Name == SearchName ? service.Review(call) : inner.Review(call);

        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default) =>
            call.Name == SearchName ? service.ExecuteAsync(call, _local, cancellationToken)
                : inner.ExecuteAsync(call, cancellationToken);

        public async Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default)
        {
            string context = await inner.BuildContextAsync("", cancellationToken).ConfigureAwait(false);
            string separator = context.Length == 0 ? "" : "\n\n";
            var files = inner is WorkspaceService { AutomaticMemory: true } ? _local : null;
            string recall = await service.RecallAsync(query, files, separator.Length, cancellationToken).ConfigureAwait(false);
            return recall.Length == 0 ? context : context + separator + recall;
        }
    }
}
