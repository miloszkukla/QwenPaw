using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapChats(RouteGroupBuilder group)
    {
        var chats = group.MapGroup("/chats");
        chats.MapGet("", (HttpContext context, string? user_id, string? channel, bool? archived, string? q) =>
        {
            var id = Agent(context).Id;
            var found = string.IsNullOrWhiteSpace(q) ? _store.Chats(id, true) : _store.Search(id, q, true);
            return found.Where(c => (archived is null || c.Archived == archived) &&
                (user_id is null || c.UserId == user_id) && (channel is null || c.Channel == channel)).Select(ChatInfo);
        });
        chats.MapPost("", (HttpContext context, JsonElement body) =>
        {
            var profile = Agent(context);
            var chat = ChatSpec.Create(profile.Id, Field(body, "name", 500) ?? "New chat", Field(body, "session_id"),
                Field(body, "user_id") ?? "default", Field(body, "channel") ?? "console") with
            {
                GroupId = Field(body, "group_id"),
                Pinned = Bool(body, "pinned")
            };
            _store.SaveChat(chat);
            return ChatInfo(chat);
        });
        chats.MapGet("/resolve", (HttpContext context, string chat_id) => ChatInfo(Chat(context, chat_id)));
        chats.MapGet("/{id}/status", (HttpContext context, string id) =>
        {
            var current = _runtime.Find(Chat(context, id).Id)?.Snapshot;
            return new
            {
                status = current is null ? "idle" : "running",
                run_id = current?.Info.Id,
                state = current?.Info.State,
                detail = current?.Status
            };
        });
        chats.MapGet("/{id}", (HttpContext context, string id, bool? full_history) =>
        {
            var chat = Chat(context, id);
            var current = _runtime.Find(chat.Id)?.Snapshot;
            var page = _store.Messages(id, limit: 6);
            var more = full_history is false && page.Count > 5;
            var messages = full_history is false ? page.TakeLast(5) : AllMessages(id, page.LastOrDefault()?.Seq ?? 0);
            return new
            {
                chat = ChatInfo(chat),
                messages = messages.Select(Envelope),
                status = current is null ? "idle" : "running",
                run_id = current?.Info.Id,
                history = new { has_more = more, next_before = more ? page[1].Message.Id : null }
            };
        });
        chats.MapGet("/{id}/messages", (HttpContext context, string id, int? limit, int? max_bytes) =>
            MessagePage(context, Chat(context, id).Id, limit ?? 5, max_bytes ?? 2 * 1024 * 1024, userOnly: false));
        chats.MapGet("/{id}/user-messages", (HttpContext context, string id, int? limit) =>
            MessagePage(context, Chat(context, id).Id, limit ?? 200, 2 * 1024 * 1024, userOnly: true));
        chats.MapGet("/{id}/user-messages/{messageId}", (HttpContext context, string id, string messageId) =>
        {
            var message = _store.GetMessage(Chat(context, id).Id, messageId)?.Message;
            if (message?.Role != Role.User)
                throw new Fault(404, "User message not found.");
            return new { text = message.Text };
        });
        chats.MapPut("/{id}", (HttpContext context, string id, JsonElement body) =>
        {
            var chat = Chat(context, id);
            var update = _store.UpdateChatDetails(chat, Field(body, "name", 500),
                body.TryGetProperty("pinned", out _) ? Bool(body, "pinned") : null,
                body.TryGetProperty("group_id", out _), Field(body, "group_id"));
            return ChatInfo(update);
        });
        chats.MapGet("/{id}/reasoning", (HttpContext context, string id) =>
        {
            var chat = Chat(context, id);
            return ConversationReasoning.Describe(chat, Provider(chat.ProviderId ?? Agent(context).ProviderId));
        });
        chats.MapPut("/{id}/reasoning", (HttpContext context, string id, JsonElement body) =>
        {
            var chat = Chat(context, id);
            var provider = SelectedProvider(body);
            if (Required(body, "model") != provider.Model || !body.TryGetProperty("effort", out _) ||
                body.EnumerateObject().Any(p => p.Name is not ("provider_id" or "model" or "effort")) ||
                body.EnumerateObject().Count() != 3)
                throw new Fault(400, "Supply provider_id, model and effort once each. Use a null effort to reset.");
            var changed = _runtime.SetChatReasoning(chat, provider, Field(body, "effort", 32));
            return ConversationReasoning.Describe(changed, provider);
        });
        chats.MapPut("/{id}/model", (HttpContext context, string id, JsonElement body) =>
        {
            var chat = Chat(context, id);
            var provider = Field(body, "provider_id") is null ? null : SelectedProvider(body);
            return ChatInfo(_runtime.SetChatProvider(chat, provider));
        });
        chats.MapPost("/{id}/archive", (HttpContext context, string id) => Archive(Chat(context, id), true));
        chats.MapPost("/{id}/unarchive", (HttpContext context, string id) => Archive(Chat(context, id), false));
        chats.MapDelete("/{id}", async (HttpContext context, string id) =>
        {
            var chat = Chat(context, id);
            if (DeleteChat == null) _store.DeleteChat(chat.Id);
            else await DeleteChat(chat.Id);
            return new { deleted = true };
        });
        chats.MapPost("/{id}/fork", (HttpContext context, string id, JsonElement body) =>
        {
            var chat = Chat(context, id);
            var messageId = Field(body, "message_id");
            if (messageId is null)
            {
                var turn = Required(body, "turn_id");
                messageId = _store.Messages(id, turn, limit: 1).SingleOrDefault()?.Message.Id ??
                    _store.GetMessage(id, turn)?.Message.Id ?? throw new Fault(404, "Turn not found.");
            }
            return ChatInfo(_store.Fork(id, messageId, Field(body, "name", 500) ?? $"{chat.Name} (fork)"));
        });
        chats.MapGet("/{id}/context", (HttpContext context, string id) =>
        {
            var chat = Chat(context, id);
            var scroll = new ScrollContextManager(_store, chat);
            var usage = scroll.Estimate(Provider(chat.ProviderId ?? Agent(context).ProviderId), context.RequestAborted);
            return new { description = scroll.Describe(usage), scroll.State.Through, scroll.State.EvictedRows, usage };
        });
        chats.MapPost("/{id}/recall", (HttpContext context, string id, RecallQuery query) =>
        {
            var chat = Chat(context, id);
            if (query.AllAgents || query.AgentId is not null && query.AgentId != chat.AgentId)
                throw new Fault(403, "Use a conversation in the selected agent.");
            return new ScrollContextManager(_store, chat).Recall.ReadForInspection(query,
                _store.HasActiveRun(chat.Id), context.RequestAborted);
        });
        chats.MapPost("/{id}/compact", async (HttpContext context, string id, string? focus) =>
        {
            var result = await _runtime.CompactAsync(Chat(context, id).Id, focus, context.RequestAborted);
            return new { result.Tokens, result.Evicted, result.Folded, result.PreFolded, result.LiveFolded,
                result.ActiveFolded, result.ReasoningFolded };
        });
    }

    private async Task<object> Archive(ChatSpec chat, bool archived)
    {
        if (ArchiveChat != null) return ChatInfo(await ArchiveChat(chat.Id, archived));
        using var lease = _runtime.ReserveIdle(chat.Id);
        chat = _store.GetChat(chat.Id) ?? throw new Fault(404, "Chat not found.");
        var update = chat with { Archived = archived, UpdatedAt = DateTimeOffset.UtcNow };
        _store.SaveChat(update);
        return ChatInfo(update);
    }

    private object ChatInfo(ChatSpec chat) => new
    {
        chat.Id,
        chat.StorageId,
        chat.AgentId,
        chat.Name,
        chat.SessionId,
        chat.UserId,
        chat.Channel,
        chat.CreatedAt,
        chat.UpdatedAt,
        chat.Pinned,
        chat.Archived,
        chat.Source,
        chat.ParentChatId,
        chat.GroupId,
        chat.ProviderId,
        status = _runtime.Find(chat.Id) is null ? "idle" : "running"
    };

    private IEnumerable<StoredMessage> AllMessages(string chatId, long through)
    {
        long after = 0;
        while (after < through)
        {
            var page = _store.Messages(chatId, after: after, limit: 64, oldestFirst: true);
            if (page.Count == 0)
                yield break;
            foreach (var row in page)
            {
                if (row.Seq > through)
                    yield break;
                yield return row;
                after = row.Seq;
            }
        }
    }

    private object MessagePage(HttpContext context, string chat, int limit, int budget, bool userOnly)
    {
        if (limit < 1 || limit > (userOnly ? 1000 : 100) || budget is < 2048 or > 4 * 1024 * 1024)
            throw new Fault(400, "Invalid page limit.");
        var before = Query(context, "before") ?? Query(context, "before_message_id");
        var after = Query(context, "after_message_id");
        if (before is not null && after is not null)
            throw new Fault(400, "Use one message cursor at a time.");
        long Position(string id) => _store.GetMessage(chat, id)?.Seq ?? throw new Fault(400, "Invalid message cursor.");
        var rows = _store.Messages(chat, before: before is null ? long.MaxValue : Position(before),
            after: after is null ? 0 : Position(after), limit: limit + 1, userOnly: userOnly, oldestFirst: after is not null);
        var more = rows.Count > limit;
        var entries = new List<object>();
        string? cursor = null;
        foreach (var row in (after is null ? rows.Reverse() : rows).Take(limit))
        {
            object item = userOnly
                ? new
                {
                    message_id = row.Message.Id,
                    preview = string.Concat(row.Message.Text.EnumerateRunes().Take(160)),
                    row.Message.CreatedAt,
                    anchor = row.Message.Id
                }
                : Envelope(row);
            budget -= JsonSerializer.SerializeToUtf8Bytes(item, Wire).Length + 1;
            if (budget < 0)
            {
                if (entries.Count == 0)
                    throw new Fault(413, "A message exceeds the page budget. Request full history.");
                more = true;
                break;
            }
            entries.Add(item);
            cursor = row.Message.Id;
        }
        if (after is null)
            entries.Reverse();
        if (userOnly)
            return new { items = entries, total = _store.UserMessageCount(chat), has_more = more, next_before = more ? cursor : null };
        return new
        {
            messages = entries,
            has_more = more,
            next_before = more && after is null ? cursor : null,
            next_after = more && after is not null ? cursor : null
        };
    }
}
