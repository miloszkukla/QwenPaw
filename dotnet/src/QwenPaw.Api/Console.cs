using System.Buffers.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapConsole(RouteGroupBuilder group)
    {
        group.MapGet("/console/push-messages", Poll);
        group.MapPost("/console/chat", ConsoleChat);
        group.MapPost("/console/chat/stop", (HttpContext context, string chat_id, string? expected_run_id) =>
        {
            var chat = Chat(context, chat_id);
            var expected = expected_run_id ?? _runtime.Find(chat.Id)?.Snapshot.Info.Id;
            return new { stopped = expected is not null && _runtime.Stop(chat.Id, expected) };
        });
        group.MapPost("/chats/{id}/runs", (HttpContext context, string id, JsonElement body) =>
        {
            var chat = Chat(context, id);
            var run = StartRun(chat, ReadInput(body));
            return RunStatus(run.Snapshot.Info);
        });
        group.MapGet("/chats/{id}/runs", (HttpContext context, string id) =>
            _store.Runs(Chat(context, id).Id).Select(RunStatus));
        group.MapGet("/runs/{id}", (HttpContext context, string id) => RunStatus(Run(context, id)));
        group.MapPost("/runs/{id}/cancel", (HttpContext context, string id) =>
            new { stopped = _runtime.Stop(Run(context, id).ChatId, id) });
        group.MapGet("/runs/{id}/events", async (HttpContext context, string id) =>
        {
            var info = Run(context, id);
            var live = _runtime.Find(info.ChatId);
            if (live?.Snapshot.Info.Id != id)
                live = null;
            if (live is null && info.State is RunState.Running or RunState.WaitingForApproval)
            {
                info = Run(context, id);
                if (info.State is RunState.Running or RunState.WaitingForApproval)
                    throw new Fault(409, "This run belongs to another host.");
            }
            await Stream(context, info, live, replay: true);
        });
        group.MapPost("/messages/send", (HttpContext context, JsonElement body) =>
        {
            if (Required(body, "channel") != "console")
                throw new Fault(400, "Only the local console is available on this endpoint.");
            var agent = Agent(context);
            var text = Required(body, "text", 1_000_000);
            var chat = ResolveChat(agent.Id, Required(body, "target_session"), Required(body, "target_user"), "console");
            if (chat.Archived || _runtime.Find(chat.Id) is not null)
                throw new Fault(409, "Restore or stop the chat before delivering a message.");
            _store.Append(chat.Id, new ChatMessage(Role.Assistant, text));
            PushMessage(chat, text);
            return new { success = true, message = "Delivered to the local console.", chat_id = chat.Id };
        });
    }

    private RunInfo Run(HttpContext context, string id)
    {
        var info = _store.GetRun(id) ?? throw new Fault(404, "Run not found.");
        Chat(context, info.ChatId);
        return info;
    }

    private static object RunStatus(RunInfo info) => new
    {
        run_id = info.Id,
        info.ChatId,
        info.ProviderId,
        info.Model,
        status = info.State,
        info.StartedAt,
        info.EndedAt,
        info.Usage,
        error = info.State == RunState.Failed ? "The run failed. See the local host for details." : null
    };

    private async Task ConsoleChat(HttpContext context, JsonElement body)
    {
        var agent = Agent(context);
        var expected = Field(body, "expected_chat_id") ?? Field(body, "chat_id");
        var session = Field(body, "session_id");
        var user = Field(body, "user_id");
        var channel = Field(body, "channel");
        var reconnect = Bool(body, "reconnect");
        var input = reconnect ? default : ReadInput(body);
        ChatSpec? chat;
        if (expected is not null)
        {
            chat = Chat(context, expected);
            if (session is not null && session != chat.SessionId || user is not null && user != chat.UserId ||
                channel is not null && channel != chat.Channel)
                throw new Fault(404, "Chat not found.");
        }
        else
        {
            session ??= "default";
            user ??= "default";
            channel ??= "console";
            chat = reconnect ? _store.FindChat(agent.Id, session, user, channel) :
                ResolveChat(agent.Id, session, user, channel);
        }

        LiveRun? live;
        if (reconnect)
        {
            live = chat is null ? null : _runtime.Find(chat.Id);
            var expectedRun = Query(context, "expected_run_id") ?? Field(body, "expected_run_id");
            if (live is null || expectedRun is not null && expectedRun != live.Snapshot.Info.Id)
            {
                context.Response.ContentType = "text/event-stream";
                return;
            }
        }
        else
        {
            live = StartRun(chat!, input);
        }
        await Stream(context, live.Snapshot.Info, live, reconnect);
    }

    private ChatSpec ResolveChat(string agentId, string session, string user, string channel)
    {
        if (_store.FindChat(agentId, session, user, channel) is { } existing)
            return existing;
        var chat = ChatSpec.Create(agentId, sessionId: session, userId: user, channel: channel);
        try
        {
            _store.SaveChat(chat);
            return chat;
        }
        catch (InvalidOperationException)
        {
            // Another client may have created the same external identity.
            if (_store.FindChat(agentId, session, user, channel) is { } winner)
                return winner;
            throw;
        }
    }

    private LiveRun StartRun(ChatSpec chat, (string Text, Attachment[]? Attachments) input) =>
        StartTurn?.Invoke(chat.Id, input.Text, input.Attachments) ??
        _runtime.Start(chat.Id, input.Text, input.Attachments);

    private static (string Text, Attachment[]? Attachments) ReadInput(JsonElement body)
    {
        var text = new List<string>();
        var files = new List<Attachment>();
        if (Field(body, "prompt", 1_000_000) is { } prompt)
            text.Add(prompt);
        if (body.TryGetProperty("input", out var input))
        {
            if (input.ValueKind == JsonValueKind.String)
                text.Add(input.GetString()!);
            else if (input.ValueKind == JsonValueKind.Array)
            {
                foreach (var message in input.EnumerateArray())
                {
                    if (Field(message, "role") is not (null or "user") ||
                        !message.TryGetProperty("content", out var content))
                        throw new Fault(400, "Only user input is accepted.");
                    if (content.ValueKind == JsonValueKind.String)
                        text.Add(content.GetString()!);
                    else if (content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in content.EnumerateArray())
                        {
                            var type = Required(part, "type");
                            if (type == "text")
                                text.Add(Field(part, "text", 1_000_000) ?? "");
                            else if (type is "image" or "file")
                            {
                                var url = Required(part, type + "_url", 24 * 1024 * 1024);
                                var marker = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                                if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || marker is <= 5 or > 130)
                                    throw new Fault(400, "Supply inline base64 data instead of a file or network address.");
                                files.Add(new Attachment(Field(part, "filename") ?? type, url[5..marker], url[(marker + 8)..]));
                            }
                            else
                                throw new Fault(400, "Unsupported input content.");
                        }
                    }
                    else
                        throw new Fault(400, "Invalid message content.");
                }
            }
            else
                throw new Fault(400, "Invalid input.");
        }

        if (body.TryGetProperty("attachments", out var attachments))
        {
            if (attachments.ValueKind != JsonValueKind.Array)
                throw new Fault(400, "Invalid attachments.");
            foreach (var item in attachments.EnumerateArray())
                files.Add(new Attachment(Required(item, "name", 255), Required(item, "media_type", 128),
                    Required(item, "data_base64", 24 * 1024 * 1024)));
        }
        var query = string.Join("\n", text);
        if (query.Length > 1_000_000 || files.Count > 10 || files.Sum(a => (long)a.DataBase64.Length) > 24 * 1024 * 1024)
            throw new Fault(413, "Input exceeds the upload limit.");
        if (files.Any(f => !Base64.IsValid(f.DataBase64) || string.IsNullOrWhiteSpace(f.DataBase64) ||
            f.Name.IndexOfAny(['/', '\\']) >= 0 || f.Name.Any(char.IsControl) ||
            !f.MediaType.Contains('/') || f.MediaType.Any(c => !char.IsAsciiLetterOrDigit(c) && !"./+-_".Contains(c))))
            throw new Fault(400, "Invalid attachment name, media type or data.");
        if (files.Count == 0 && string.IsNullOrWhiteSpace(query))
            throw new Fault(400, "Chat input is empty.");
        return (query, files.Count == 0 ? null : files.ToArray());
    }
}
