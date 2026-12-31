using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;
using QwenPaw.Inbox;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private BackgroundTasks? Tasks { get; init; }
    private sealed record Push(string AgentId, string SessionId, string Text, double CreatedAt);
    private readonly List<Push> _pushes = [];

    private static double Timestamp(DateTimeOffset date) => date.ToUnixTimeMilliseconds() / 1000.0;

    private void PushMessage(ChatSpec chat, string text)
    {
        lock (_pushes)
        {
            _pushes.Add(new Push(chat.AgentId, chat.SessionId, text, Timestamp(DateTimeOffset.UtcNow)));
            if (_pushes.Count > 500) _pushes.RemoveAt(0);
        }
    }

    private object Poll(HttpContext context, string? session_id)
    {
        var id = Agent(context).Id;
        Push[] messages;
        lock (_pushes)
        {
            var cutoff = Timestamp(DateTimeOffset.UtcNow.AddSeconds(-60));
            _pushes.RemoveAll(item => item.CreatedAt < cutoff);
            messages = _pushes.Where(item => item.AgentId == id &&
                (session_id is null || item.SessionId == session_id)).ToArray();
            if (session_id is not null)
                _pushes.RemoveAll(item => item.AgentId == id && item.SessionId == session_id);
        }
        var notifications = Tasks?.Inbox.Notifications(id) ?? [];
        return new
        {
            messages,
            pending_approvals = Pending(id).Select(ApprovalData),
            notification_events = notifications.Select(n => new
            {
                n.Id,
                n.Category,
                n.AgentId,
                n.Title,
                n.Body,
                n.SessionId,
                n.InboxEventId,
                created_at = Timestamp(n.CreatedAt)
            })
        };
    }

    private static string[] Strings(JsonElement body, string name, int maximum)
    {
        if (!body.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null) return [];
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maximum)
            throw new Fault(400, $"Invalid {name}.");
        return array.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 512 } text
                ? text : throw new Fault(400, $"Invalid {name} value.")).ToArray();
    }

    private void MapInbox(RouteGroupBuilder group, InboxStore inbox)
    {
        var routes = group.MapGroup("/console/inbox");
        routes.MapGet("/events", (HttpContext context, int? limit, int? offset, string? source_type,
            string? status, bool? unread_only, bool? exclude_acl_pending, string? event_id) =>
        {
            var sources = context.Request.Query["source_types"].OfType<string>().ToList();
            if (source_type is not null) sources.Add(source_type);
            var page = inbox.Query(Agent(context).Id, unread_only ?? false, limit ?? 50, offset ?? 0,
                sources, status, event_id, exclude_acl_pending ?? false);
            return new { events = page.Events.Select(EventView), page.Total, page.UnreadCount };
        });
        routes.MapPost("/read", (HttpContext context, JsonElement body) =>
        {
            var agent = Agent(context).Id;
            if (Field(body, "agent_id") is { } id && id != agent)
                throw new Fault(400, "Conflicting agent identifiers.");
            var updated = Bool(body, "all") ? inbox.MarkAllRead(agent, Strings(body, "source_types", 500))
                : inbox.MarkRead(agent, Strings(body, "event_ids", 5000));
            return new { updated };
        });
        routes.MapDelete("/events/{id}", (HttpContext context, string id) =>
        {
            var result = inbox.Delete(Agent(context).Id, id);
            return result.Deleted ? result : throw new Fault(404, "Event not found.");
        });
        routes.MapGet("/traces/{runId}", (HttpContext context, string runId) =>
        {
            var trace = inbox.GetTrace(Agent(context).Id, runId) ?? throw new Fault(404, "Trace not found.");
            return new
            {
                trace.RunId,
                trace.Status,
                trace.Meta,
                trace.Error,
                created_at = Timestamp(trace.CreatedAt),
                completed_at = trace.CompletedAt is { } finished ? Timestamp(finished) : (double?)null,
                events = trace.Events.Select(TraceView)
            };
        });
        routes.MapGet("/pending", (HttpContext context) => inbox.Pending(Agent(context).Id).Select(EventView));
    }

    private static object EventView(InboxMessage item)
    {
        var payload = new Dictionary<string, object>();
        if (item.Payload is { ValueKind: JsonValueKind.Object } data)
            foreach (var field in data.EnumerateObject()) payload[field.Name] = field.Value;
        if (item.RunId is not null) payload["run_id"] = item.RunId;
        if (item.SessionId is not null) payload["session_id"] = item.SessionId;
        return new
        {
            item.Id,
            item.AgentId,
            item.SourceType,
            item.SourceId,
            item.EventType,
            item.Status,
            item.Severity,
            item.Title,
            item.Body,
            item.Read,
            item.Decision,
            payload,
            created_at = Timestamp(item.CreatedAt)
        };
    }

    private static object TraceView(TraceEntry entry)
    {
        var message = entry.Event;
        var content = new List<object>();
        if (message.Role == Role.Tool)
            content.Add(new
            {
                type = "tool_result",
                id = message.ToolCallId,
                name = message.ToolName,
                output = new[] { new { type = "text", text = message.Text } }
            });
        else if (message.Text.Length > 0)
            content.Add(new { type = "text", text = message.Text });
        foreach (var call in message.ToolCalls ?? [])
            content.Add(new { type = "tool_call", call.Id, call.Name, input = call.Arguments });
        return new
        {
            at = Timestamp(entry.At),
            @event = new { message.Id, message.Role, name = message.ToolName ?? message.Role.ToString().ToLowerInvariant(), content }
        };
    }
}
