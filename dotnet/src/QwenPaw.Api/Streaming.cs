using System.Text.Json;
using Microsoft.AspNetCore.Http;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private static readonly JsonSerializerOptions Wire = CreateWire();

    private static JsonSerializerOptions CreateWire()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ConfigureJson(options);
        return options;
    }

    private static object Envelope(StoredMessage row)
    {
        var message = row.Message;
        var blocks = new List<object>();
        var text = EvictionIndex.VisibleText(message);
        if (message.Role == Role.Tool)
        {
            blocks.Add(new
            {
                type = "data",
                data = new { call_id = message.ToolCallId, name = message.ToolName, output = text, message.IsError }
            });
        }
        else if (text.Length != 0)
        {
            blocks.Add(new { type = "text", text, delta = false, index = 0, msg_id = message.Id });
        }
        foreach (var call in message.ToolCalls ?? [])
        {
            blocks.Add(new
            {
                type = "data",
                data = new { call_id = call.Id, name = call.Name, arguments = call.Arguments }
            });
        }
        foreach (var file in message.Attachments ?? [])
        {
            var url = $"data:{file.MediaType};base64,{file.DataBase64}";
            if (file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                blocks.Add(new { type = "image", image_url = url, file.Name });
            else
                blocks.Add(new { type = "file", file_url = url, file.Name });
        }
        return new
        {
            @object = "message",
            message.Id,
            message.Role,
            type = message.Role == Role.Tool ? "plugin_call_output" :
                message.ToolCalls is { Length: > 0 } ? "plugin_call" : "message",
            content = blocks,
            status = message.IsError ? "failed" : message.IsPartial ? "in_progress" : "completed",
            message.CreatedAt,
            metadata = new
            {
                qwenpaw_transcript_position = new { turn_id = row.RunId ?? message.Id, row.Seq }
            }
        };
    }

    private async Task Stream(HttpContext context, RunInfo info, LiveRun? live, bool replay)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["X-QwenPaw-Run-Id"] = Uri.EscapeDataString(info.Id);
        response.Headers["X-QwenPaw-Chat-Id"] = Uri.EscapeDataString(info.ChatId);
        response.Headers["X-Accel-Buffering"] = "no";
        await response.StartAsync(token);

        async Task Emit(object item)
        {
            await response.WriteAsync("data: " + JsonSerializer.Serialize(item, Wire) + "\n\n", token);
            await response.Body.FlushAsync(token);
        }

        string? approvalId = null, draftId = null, completedId = null;
        string draft = "";
        long cursor = 0;
        int seenCount = -1;
        object? last = null;

        async Task WriteSnapshot(RunSnapshot snapshot)
        {
            // The live feed may coalesce rapid updates. Read completed messages by
            // sequence to recover every intermediate call and result for this run.
            if (snapshot.Messages != seenCount || snapshot.IsTerminal)
            {
                seenCount = snapshot.Messages;
                while (true)
                {
                    var rows = _store.Messages(info.ChatId, info.Id, after: cursor, limit: 32, oldestFirst: true);
                    foreach (var row in rows)
                    {
                        if (row.Message.IsPartial && !snapshot.IsTerminal)
                            break;
                        cursor = row.Seq;
                        if (row.Message.Role == Role.User)
                            continue;
                        var item = Envelope(row);
                        await Emit(item);
                        if (row.Message.Role == Role.Assistant)
                        {
                            completedId = row.Message.Id;
                            last = item;
                        }
                    }
                    if (rows.Count < 32 || rows[^1].Seq != cursor)
                        break;
                }
            }

            if (!snapshot.IsTerminal && snapshot.Partial is { } message && message.Id != completedId)
            {
                var text = EvictionIndex.VisibleText(message);
                var delta = message.Id == draftId && text.StartsWith(draft, StringComparison.Ordinal);
                if (text.Length > 0 && (!delta || text.Length != draft.Length))
                {
                    await Emit(new
                    {
                        @object = "content",
                        type = "text",
                        text = delta ? text[draft.Length..] : text,
                        delta = delta || message.Id != draftId,
                        index = 0,
                        msg_id = message.Id
                    });
                }
                (draftId, draft) = (message.Id, text);
            }
            if (snapshot.Approval is { LocalOnly: false } approval && approval.Id != approvalId && !snapshot.IsTerminal)
            {
                approvalId = approval.Id;
                await Emit(new { type = "approval_required", approval = ApprovalData(approval) });
            }
            if (replay)
            {
                await Emit(new { type = "replay_end" });
                replay = false;
            }
            if (snapshot.IsTerminal)
            {
                await Emit(new
                {
                    @object = "response",
                    info.Id,
                    status = snapshot.Info.State,
                    snapshot.Info.Usage,
                    output = last is null ? [] : new[] { last },
                    error = snapshot.Info.State == RunState.Failed ? "The run failed." : null
                });
            }
        }

        if (live is null)
            await WriteSnapshot(new RunSnapshot(info));
        else
            await foreach (var snapshot in live.WatchAsync(token))
                await WriteSnapshot(snapshot);
    }
}
