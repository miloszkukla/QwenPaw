using System.Text;
using System.Text.Json;

namespace QwenPaw.HubClient;

internal sealed record ChatAgent(string Id, string Name);
internal sealed record ChatItem(string Id, string Name);
internal sealed record ChatLine(string Id, string Role, string Text);
internal sealed record ChatPage(ChatLine[] Messages, string? Before);
internal sealed record ChatPulse(string ChatId, string RunId, ChatLine? Message);

internal sealed partial class HubChat(HubConnection connection)
{
    private const int PageSize = 50;
    private const int LineLimit = 1_000_000;

    public async Task<ChatAgent[]> AgentsAsync(CancellationToken ct)
    {
        var result = await connection.GetAsync<JsonElement>("/api/agents", ct);
        List<ChatAgent> agents = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var item in ArrayItems(Field(result, "agents"), 1024))
        {
            ct.ThrowIfCancellationRequested();
            if (Field(item, "enabled").ValueKind == JsonValueKind.False) continue;
            var id = Id(Text(item, "id"));
            if (!ids.Add(id)) throw Invalid();
            agents.Add(new(id, Label(item, id)));
        }
        return [.. agents];
    }

    public async Task<ChatItem[]> ListAsync(string agentId, CancellationToken ct)
    {
        var result = await connection.GetAsync<JsonElement>(
            $"/api/chats?agent_id={Query(agentId)}&archived=false", ct);
        List<ChatItem> chats = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var item in ArrayItems(result, 10_000))
        {
            ct.ThrowIfCancellationRequested();
            if (Text(item, "agent_id") != agentId) throw Invalid();
            if (Field(item, "archived").ValueKind == JsonValueKind.True) continue;
            var id = RouteId(Text(item, "id"));
            if (!ids.Add(id)) throw Invalid();
            chats.Add(new(id, Label(item, id)));
        }
        return [.. chats];
    }

    public async Task<ChatPage> HistoryAsync(string agentId, string chatId, string? before, CancellationToken ct)
    {
        var path = $"/api/chats/{Segment(chatId)}/messages?agent_id={Query(agentId)}&limit={PageSize}&max_bytes=4194304";
        if (before != null) path += "&before=" + Query(before);
        var page = await connection.GetAsync<JsonElement>(path, ct);
        var messages = Field(page, "messages");
        List<ChatLine> lines = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var message in ArrayItems(messages, PageSize))
        {
            ct.ThrowIfCancellationRequested();
            if (Text(message, "object") != "message" || !ids.Add(Id(Text(message, "id")))) throw Invalid();
            if (Visible(message) is { } line) lines.Add(line);
        }

        // Even a page containing only tool results advances using the server's original cursor.
        string? next = Flag(page, "has_more") ? Id(Text(page, "next_before")) : null;
        if (next != null && (next == before || messages.GetArrayLength() == 0 || next != Text(messages[0], "id")))
            throw Invalid();
        return new([.. lines], next);
    }

    public async Task<string?> ActiveRunAsync(string agentId, string chatId, CancellationToken ct)
    {
        var status = await connection.GetAsync<JsonElement>(
            $"/api/chats/{Segment(chatId)}/status?agent_id={Query(agentId)}", ct);
        return Text(status, "status") switch
        {
            "idle" when Field(status, "run_id").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined => null,
            "running" => RouteId(Text(status, "run_id")),
            _ => throw Invalid()
        };
    }

    public async Task<bool> StopAsync(string agentId, string runId, CancellationToken ct)
    {
        var result = await connection.PostAsync<JsonElement>(
            $"/api/runs/{Segment(runId)}/cancel?agent_id={Query(agentId)}", null, ct);
        return Flag(result, "stopped");
    }

    private static ChatLine? Visible(JsonElement envelope)
    {
        var role = Text(envelope, "role");
        if (Text(envelope, "object") != "message" || role is not ("user" or "assistant") ||
            Text(envelope, "type") is not ("message" or "plugin_call")) return null;
        string id = Id(Text(envelope, "id"));
        var result = new StringBuilder();
        foreach (var block in ArrayItems(Field(envelope, "content"), 1024))
        {
            if (Text(block, "type") != "text") continue;
            if (Text(block, "msg_id") is { } blockId && id != blockId) throw Invalid();
            string text = Text(block, "text") ?? throw Invalid();
            if (text.Length > LineLimit - result.Length) throw Limit();
            result.Append(text);
        }
        return result.Length == 0 ? null : new(id, role, result.ToString());
    }

    private static string Label(JsonElement item, string fallback)
    {
        var name = Text(item, "name");
        return string.IsNullOrWhiteSpace(name) || name.Length > 512 || name.Any(char.IsControl) ? fallback : name;
    }

    private static string Id(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 512 && !id.Any(char.IsControl) ? id : throw Invalid();

    private static string RouteId(string? value)
    {
        string id = Id(value);
        return id is "." or ".." || id.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0 ? throw Invalid() : id;
    }

    private static string Segment(string id) => Uri.EscapeDataString(RouteId(id));
    private static string Query(string id) => Uri.EscapeDataString(Id(id));

    private static JsonElement.ArrayEnumerator ArrayItems(JsonElement element, int max)
    {
        if (element.ValueKind != JsonValueKind.Array) throw Invalid();
        if (element.GetArrayLength() > max) throw Limit();
        return element.EnumerateArray();
    }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static bool Flag(JsonElement item, string key) => Field(item, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid()
    };

    private static string? Text(JsonElement item, string key)
    {
        var value = Field(item, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw Invalid(); }
    }

    private static HubClientException Invalid() => new("Unexpected Hub chat response. Refresh the chat.");
    private static HubClientException Limit() => new("The Hub chat exceeded a safety limit. Refresh the chat.");
}
