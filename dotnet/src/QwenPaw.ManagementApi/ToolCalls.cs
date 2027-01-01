using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Inbox;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private void ToolCalls(RouteGroupBuilder group)
    {
        const string path = "/tool-calls";
        Map(group, "GET", path, call => ListCalls(call, call.Query("chat_id")));
        Map(group, "GET", path + "/{chatId}", call => ListCalls(call, call.Route("chatId")));
        Map(group, "POST", path + "/{chatId}/{id}/{action}", ControlCall);
    }

    private object ListCalls(Call call, string? chatId)
    {
        if (call.Query("chat_id") is { } selector && selector != chatId)
            throw new Rejected(400, "Chat selectors must agree.");
        if (chatId != null) Chat(call, chatId);
        int limit = 100;
        if (call.Query("limit") is { } text && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
                out limit) || limit is < 1 or > 100)) throw new Rejected(400, "Use a limit from 1 to 100.");
        var items = _host.Offloads.ActiveCalls(call.AgentId, chatId, limit, out var total).Select(item => new
        {
            agent_id = item.AgentId,
            chat_id = item.ChatId,
            run_id = item.RunId,
            tool_call_id = item.Id,
            tool_name = item.Name,
            status = item.Status.ToString().ToLowerInvariant(),
            elapsed = item.Elapsed.TotalSeconds,
            offload_remaining = item.MoveRemaining?.TotalSeconds,
            can_keep = item.CanKeep,
            can_move = item.CanMove,
            can_cancel = item.CanCancel
        }).ToArray();
        return new { items, count = items.Length, total };
    }

    private object ControlCall(Call call)
    {
        var chat = Chat(call, call.Route("chatId"));
        var id = call.Route("id");
        var action = call.Route("action") switch
        {
            "keep" => ToolCallAction.Keep,
            "offload" or "move" => ToolCallAction.Move,
            "cancel" => ToolCallAction.Cancel,
            _ => throw new KeyNotFoundException()
        };
        call.Body.Only("run_id", "confirm");
        call.Confirm();
        string runId = call.Body.Need("run_id", 128);
        if (call.Query("run_id") is { } run && run != runId || call.Query("chat_id") is { } key && key != chat.Id)
            throw new Rejected(400, "Chat and run selectors must agree.");
        call.Token.ThrowIfCancellationRequested();
        if (!_host.Offloads.Control(call.AgentId, runId, id, action, chat.Id))
            throw new Rejected(409, "This call is no longer available for that action. Refresh the active calls.");
        call.Context.Response.StatusCode = StatusCodes.Status202Accepted;
        return new { status = "accepted", tool_call_id = id };
    }
}
