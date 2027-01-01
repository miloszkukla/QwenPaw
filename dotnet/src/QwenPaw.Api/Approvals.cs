using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Runtime;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapApprovals(RouteGroupBuilder group)
    {
        group.MapGet("/approval/list", (HttpContext context, string? session_id) =>
        {
            var pending = Pending(Agent(context).Id)
                .Where(a => session_id is null || _store.GetChat(a.ChatId)?.SessionId == session_id)
                .Select(ApprovalData).ToList();
            return new { pending_approvals = pending, count = pending.Count };
        });
        group.MapPost("/approval/approve", (HttpContext context, JsonElement body) => Decide(context, body, true));
        group.MapPost("/approval/deny", (HttpContext context, JsonElement body) => Decide(context, body, false));
    }

    private IEnumerable<ToolApproval> Pending(string agentId) =>
        _runtime.Active.Select(run => run.Snapshot.Approval).OfType<ToolApproval>()
            .Where(a => !a.LocalOnly && a.AgentId == agentId && a.ExpiresAt > DateTimeOffset.UtcNow)
            .DistinctBy(a => (a.ChatId, a.RunId, a.Id));

    private object ApprovalData(ToolApproval approval)
    {
        var chat = _store.GetChat(approval.ChatId);
        return new
        {
            request_id = approval.Id,
            session_id = chat?.SessionId,
            root_session_id = chat?.SessionId,
            approval.AgentId,
            owner_agent_id = approval.AgentId,
            approval.RunId,
            approval.ChatId,
            tool_name = approval.Call.Name,
            approval.Call.Arguments,
            approval.Warning,
            approval.ExpiresAt
        };
    }

    private object Decide(HttpContext context, JsonElement body, bool approve)
    {
        var requestId = Required(body, "request_id");
        var session = Required(body, "session_id");
        if (approve && Field(body, "scope") is not (null or "exact"))
            throw new Fault(400, "Only single-call approval is supported.");
        var request = Pending(Agent(context).Id).SingleOrDefault(a => a.Id == requestId)
            ?? throw new Fault(404, "Pending approval not found.");
        var chat = Chat(context, request.ChatId);
        if (session != chat.SessionId || Field(body, "user_id") is { } user && user != chat.UserId ||
            Field(body, "run_id") is { } run && run != request.RunId ||
            Field(body, "chat_id") is { } id && id != chat.Id)
            throw new Fault(404, "Pending approval not found.");
        var accepted = Tasks?.Decide(request, approve) ?? _runtime.Decide(request.ChatId, request.RunId, request.Id, approve);
        if (!accepted)
            throw new Fault(409, "The approval has already been resolved or has expired.");
        return new
        {
            success = true,
            message = approve ? "Approved for this call." : "Denied.",
            tool_name = request.Call.Name,
            request_id = request.Id
        };
    }
}
