using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QwenPaw.Channels;

// A2A request IDs and task IDs can be numbers. Preserve their JSON types in the nested response.
internal sealed record XiaoYiRequest(string Session, JsonElement TaskId, JsonElement RequestId,
    string? EventId, string? Text, string? Control)
{
    private static readonly JsonSerializerOptions HashOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static XiaoYiRequest? Read(JsonElement frame, string agent, ChannelAccess access)
    {
        if (frame.Field("agentId").ValueKind != JsonValueKind.Undefined && frame.Text("agentId") != agent)
            return null;
        var parameters = frame.Field("params");
        var session = parameters.Text("sessionId") ?? frame.Text("sessionId");
        if (string.IsNullOrWhiteSpace(session) || !access.Accepts(session, session))
            return null;

        var method = frame.Text("method");
        var action = frame.Text("action");
        var requestId = frame.Field("id");
        string? control = method == "clearContext" || action == "clear" ? "cleared" :
            method == "tasks/cancel" || action == "tasks/cancel" ? "canceled" : null;
        if (control != null)
        {
            if (!ValidId(requestId))
                return null;
            return new(session, requestId, requestId, null, null, control);
        }

        if (method != "message/stream")
            return null;
        var native = parameters.Field("message");
        var parts = native.Field("parts");
        if (parts.ValueKind != JsonValueKind.Array)
            return null;
        string text = string.Join(' ', parts.EnumerateArray()
            .Where(p => p.Text("kind") == "text")
            .Select(p => p.Text("text")).Where(t => !string.IsNullOrEmpty(t))).Trim();
        if (text.Length == 0)
            return null;

        var taskId = parameters.Field("id");
        if (Missing(taskId))
            taskId = requestId;
        if (!ValidId(taskId) || !Missing(requestId) && !ValidId(requestId))
            return null;

        var nativeId = native.Field("messageId");
        bool hasMessage = ValidId(nativeId);
        var stable = hasMessage ? nativeId : requestId;
        string eventId = "xiaoyi:event:" + (ValidId(stable)
            ? Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new object[] { session, hasMessage ? "message" : "request", stable }, HashOptions)))
            : Guid.NewGuid().ToString("N"));

        // Detach the two small identifiers from the incoming document before retaining the route.
        return new(session, JsonSerializer.SerializeToElement(taskId), Missing(requestId)
            ? JsonSerializer.SerializeToElement(Guid.NewGuid()) : JsonSerializer.SerializeToElement(requestId),
            eventId, text, null);
    }

    private static bool Missing(JsonElement id) => id.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
        id.ValueKind == JsonValueKind.String && id.GetString() == "";

    private static bool ValidId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => id.GetString() is { Length: <= 512 } value && !string.IsNullOrWhiteSpace(value),
        JsonValueKind.Number => id.TryGetInt64(out _),
        _ => false
    };
}

internal sealed record XiaoYiRoute(string Session, JsonElement TaskId, JsonElement RequestId)
{
    internal static string ArtifactId() => "artifact_" + Guid.NewGuid().ToString("N")[..16];

    internal object Response(string agent, object result) => new
    {
        msgType = "agent_response",
        agentId = agent,
        sessionId = Session,
        taskId = TaskId,
        msgDetail = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = RequestId, result })
    };

    internal object Status(string agent, string state, string text) => Response(agent, new
    {
        taskId = TaskId,
        kind = "status-update",
        final = false,
        status = new { state, message = new { role = "agent", parts = new[] { new { kind = "text", text } } } }
    });

    internal object Artifact(string agent, string id, string text, bool lastChunk, bool final = false) =>
        Response(agent, new
        {
            taskId = TaskId,
            kind = "artifact-update",
            append = true,
            lastChunk,
            final,
            artifact = new { artifactId = id, parts = new[] { new { kind = "text", text } } }
        });
}
