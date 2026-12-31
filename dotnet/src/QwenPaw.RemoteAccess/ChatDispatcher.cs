using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

/// <summary>Translate a console.request into a closed set of chat operations without forwarding HTTP.</summary>
internal static class ChatDispatcher
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    internal static RemoteChatRequest? Parse(ReadOnlyMemory<byte> payload, string requestId, Guid nodeId,
        string accountId, string profileId)
    {
        if (payload.Length is 0 or > 256 * 1024 || nodeId == Guid.Empty || !ValidBinding(requestId) ||
            !ValidBinding(accountId) || !ValidBinding(profileId))
            return null;

        try
        {
            using var document = JsonDocument.Parse(payload, Options);
            var root = document.RootElement;
            if (!Fields(root, "method", "path", "agent_id", "query", "headers", "body", "run_id") ||
                String(root, "method") is not { } method || String(root, "path") is not { Length: <= 256 } path ||
                String(root, "agent_id", "default") is not { } agent || !Identifier(agent) ||
                String(root, "query", "") is not { Length: <= 512 } query ||
                String(root, "body", "") is not { } body)
                return null;

            bool send = method == "POST" && path == "/console/chat";
            if (root.TryGetProperty("headers", out var headers) && !SafeHeaders(headers, send))
                return null;

            RemoteChatRequest Request(RemoteChatOperation operation, string? chatId = null, string? text = null,
                string? expectedRunId = null, int? limit = null, string? before = null, string? relayRunId = null) =>
                new(profileId, accountId, nodeId, requestId, agent, operation, chatId, text, expectedRunId,
                    limit, before, relayRunId);

            if (send)
            {
                string? run = String(root, "run_id");
                if (query.Length != 0 || (root.TryGetProperty("run_id", out _) && !BoundRun(run, nodeId)) ||
                    ReadInput(body) is not { } input)
                    return null;
                return Request(RemoteChatOperation.SendText, input.ChatId, input.Text, relayRunId: run);
            }

            if (body.Length != 0 || root.TryGetProperty("run_id", out _))
                return null;
            if (method == "POST" && path == "/console/chat/stop")
            {
                var values = Parameters(query);
                if (values is not { Count: 2 } || !values.TryGetValue("chat_id", out var chat) ||
                    !values.TryGetValue("expected_run_id", out var expected))
                    return null;
                return Request(RemoteChatOperation.StopRun, chat, expectedRunId: expected);
            }

            if (method != "GET") return null;
            if (path == "/chats" && query.Length == 0)
                return Request(RemoteChatOperation.ListChats);
            var parts = path.Split('/');
            if (parts is not ["", "chats", var id, ..] || !Identifier(id) ||
                id is "resolve" or "groups" or "thinking-default" or "harness" or "actions")
                return null;
            if (parts.Length == 3 && query is "" or "full_history=false")
                return Request(RemoteChatOperation.ReadChat, id);
            if (parts is ["", "chats", _, "status"] && query.Length == 0)
                return Request(RemoteChatOperation.ReadStatus, id);
            if (parts is not ["", "chats", _, "messages"] || Parameters(query) is not { } page)
                return null;

            int? limit = null;
            if (page.Remove("limit", out var size))
            {
                if (size[0] == '0' || !int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture,
                    out int count) || count is < 1 or > 100)
                    return null;
                limit = count;
            }
            if (!page.Remove("before", out var before))
                page.Remove("before_message_id", out before);
            return page.Count == 0 ? Request(RemoteChatOperation.ReadMessages, id, limit: limit, before: before) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // Invalid UTF-8 and unpaired JSON escapes can fail while reading individual properties.
            return null;
        }
    }

    private static bool ValidBinding(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool Identifier(string value) =>
        value.Length is > 0 and <= 200 && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '-');

    private static bool BoundRun(string? value, Guid nodeId) =>
        value is { Length: 134 } && value.StartsWith($"{nodeId:D}.", StringComparison.Ordinal) &&
        value[101] == '.' && value.AsSpan(37, 64).IndexOfAnyExcept("0123456789abcdef") < 0 &&
        value.AsSpan(102).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string? String(JsonElement obj, string name, string? missing = null) =>
        !obj.TryGetProperty(name, out var item) ? missing :
            item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static bool Fields(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in obj.EnumerateObject())
            if (!names.Contains(field.Name)) return false;
        return true;
    }

    private static bool SafeHeaders(JsonElement headers, bool send)
    {
        if (!Fields(headers, "content-type", "accept")) return false;
        if (headers.TryGetProperty("content-type", out _) &&
            String(headers, "content-type") is not ("application/json" or "application/json; charset=utf-8"))
            return false;
        var accept = String(headers, "accept", "*/*");
        return accept is "*/*" or "application/json" || (send && accept == "text/event-stream");
    }

    private static Dictionary<string, string>? Parameters(string query)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        if (query.Length == 0) return result;
        foreach (var item in query.Split('&'))
        {
            int equals = item.IndexOf('=');
            if (equals <= 0 || !Identifier(item[(equals + 1)..]) ||
                !result.TryAdd(item[..equals], item[(equals + 1)..]))
                return null;
        }
        return result;
    }

    private static (string ChatId, string Text)? ReadInput(string body)
    {
        if (body.Length is 0 or > 131072 || body.Length % 4 != 0) return null;
        byte[] bytes = Convert.FromBase64String(body);
        if (bytes.Length > 65536 || Convert.ToBase64String(bytes) != body) return null;

        using var document = JsonDocument.Parse(bytes, Options);
        var root = document.RootElement;
        if (!Fields(root, "expected_chat_id", "chat_id", "input") ||
            root.TryGetProperty("expected_chat_id", out _) == root.TryGetProperty("chat_id", out _) ||
            (String(root, "expected_chat_id") ?? String(root, "chat_id")) is not { } chat || !Identifier(chat) ||
            !root.TryGetProperty("input", out var input))
            return null;

        if (input.ValueKind == JsonValueKind.Array)
        {
            if (input.GetArrayLength() != 1) return null;
            var user = input[0];
            if (!Fields(user, "role", "content") || String(user, "role") != "user" ||
                !user.TryGetProperty("content", out input))
                return null;

            if (input.ValueKind == JsonValueKind.Array)
            {
                if (input.GetArrayLength() != 1) return null;
                var part = input[0];
                if (!Fields(part, "type", "text") || String(part, "type") != "text" ||
                    !part.TryGetProperty("text", out input))
                    return null;
            }
        }

        if (input.ValueKind != JsonValueKind.String || input.GetString() is not { } text ||
            string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 32768 ||
            text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ||
            text.AsSpan().TrimStart().StartsWith("/"))
            return null;
        return (chat, text);
    }
}
