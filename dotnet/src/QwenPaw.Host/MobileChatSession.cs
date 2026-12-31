using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.RemoteAccess;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Host;

internal sealed record MobileIdentity(string Profile, string Account, Guid Node)
{
    internal string Owner { get; } = "mobile-" + Digest("owner", Profile, Account, Node.ToString("D"));
    internal static string Digest(params string[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
    public override string ToString() => "Mobile chat identity";
}

/// <summary>One grant ends with the connection. No route reaches the local owner API or slash commands.</summary>
internal sealed class MobileChatSession
{
    private readonly PawHost _host;
    private readonly MobileIdentity _identity;
    private readonly ProviderProfile _provider;
    private readonly Lock _gate = new();
    private LiveRun? _active;
    private bool _closed;
    internal ChatSpec Chat { get; }

    internal MobileChatSession(PawHost host, MobileIdentity identity, ChatSpec chat)
    {
        _host = host;
        _identity = identity;
        Chat = chat;
        if (chat.ProviderId == null || !Matches(chat))
            throw new ArgumentException("Only a dedicated mobile chat can be shared.");
        _provider = host.Provider(chat.ProviderId);
    }

    private bool Matches(ChatSpec? chat) =>
        chat is { Channel: "mobile", Source: "mobile", ParentChatId: null, Archived: false } &&
        chat.UserId == _identity.Owner && chat.AgentId == Chat.AgentId && chat.Id == Chat.Id &&
        chat.ProviderId == Chat.ProviderId && chat.StorageId == Chat.StorageId && chat.SessionId == Chat.SessionId;

    private bool Valid() => !_closed && Matches(_host.Store.GetChat(Chat.Id)) &&
        _host.Store.Providers().Any(p => p.Id == _provider.Id && JsonSerializer.Serialize(p) == JsonSerializer.Serialize(_provider));

    internal ValueTask<RemoteChatResponse?> HandleAsync(RemoteChatRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (request.ProfileId != _identity.Profile || request.NodeId != _identity.Node ||
                request.AccountId != _identity.Account || request.AgentId != Chat.AgentId ||
                string.IsNullOrWhiteSpace(request.RequestId) || !Valid())
                return ValueTask.FromResult<RemoteChatResponse?>(null);
            return ValueTask.FromResult(Dispatch(request, token));
        }
    }

    private RemoteChatResponse? Dispatch(RemoteChatRequest request, CancellationToken token)
    {
        var current = _active is { Snapshot.IsTerminal: false } live ? live.Snapshot.Info.Id : null;
        var state = current == null ? "idle" : "running";
        var chat = _host.Chat(Chat.Id);
        var summary = new
        {
            id = chat.Id, name = chat.Name, agent_id = chat.AgentId, session_id = chat.SessionId,
            channel = "console", source = "mobile", created_at = chat.CreatedAt, updated_at = chat.UpdatedAt,
            status = state
        };
        if (request.Operation == RemoteChatOperation.ListChats)
            return RemoteChatResponse.Json(new[] { summary });
        if (request.ChatId != chat.Id) return null;
        switch (request.Operation)
        {
            case RemoteChatOperation.ReadStatus:
                return RemoteChatResponse.Json(new { status = state, run_id = current });
            case RemoteChatOperation.ReadChat:
                var page = Page(5, long.MaxValue);
                return RemoteChatResponse.Json(new
                {
                    chat = summary, messages = page.Items, status = state, run_id = current,
                    history = new { has_more = page.Before != null, next_before = page.Before }
                });
            case RemoteChatOperation.ReadMessages:
                if (request.Limit is < 1 or > 100) return null;
                long before = long.MaxValue;
                if (request.Before != null)
                {
                    if (_host.Store.GetMessage(chat.Id, request.Before) is not { } cursor) return null;
                    before = cursor.Seq;
                }
                var messages = Page(request.Limit ?? 5, before);
                return RemoteChatResponse.Json(new
                {
                    messages = messages.Items, has_more = messages.Before != null, next_before = messages.Before
                });
            case RemoteChatOperation.StopRun:
                if (current == null || request.ExpectedRunId != current) return null;
                return RemoteChatResponse.Json(new { stopped = _host.Runtime.Stop(chat.Id, current) });
            case RemoteChatOperation.SendText:
                if (string.IsNullOrWhiteSpace(request.Text) || request.Text.AsSpan().TrimStart().StartsWith("/") ||
                    Encoding.UTF8.GetByteCount(request.Text) > 32768 ||
                    request.Text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))) return null;
                if (current != null) return Conflict();
                token.ThrowIfCancellationRequested();
                string Key(string kind, string id) => MobileIdentity.Digest(kind, _identity.Owner, id);
                if (!_host.Store.ClaimMobileRequest(Chat, Key("request", request.RequestId),
                    request.RelayRunId == null ? null : Key("run", request.RelayRunId))) return Conflict();
                token.ThrowIfCancellationRequested();
                try { _active = _host.Runtime.StartMobile(Chat, _provider, request.Text); }
                catch (ChatBusyException) { return Conflict(); }
                _host.NotifyMobileTurn(Chat.Id);
                return new(200, "text/event-stream", Events(_active, token), _active.Snapshot.Info.Id);
            default:
                return null;
        }
    }

    private static RemoteChatResponse Conflict() =>
        RemoteChatResponse.Json(new { error = "This conversation is busy or the request was already received." }, 409);

    private static bool Visible(ChatMessage message) =>
        message.Role is Role.User or Role.Assistant && message.ToolCalls is not { Length: > 0 } &&
        message.ContextTag == null && !message.IsError;

    private static object Envelope(StoredMessage row) => new
    {
        @object = "message", id = row.Message.Id, role = row.Message.Role == Role.User ? "user" : "assistant",
        type = "message", created_at = row.Message.CreatedAt, status = row.Message.IsPartial ? "in_progress" : "completed",
        content = new[] { new { type = "text", text = EvictionIndex.VisibleText(row.Message), delta = false,
            index = 0, msg_id = row.Message.Id } }
    };

    private (object[] Items, string? Before) Page(int limit, long before)
    {
        var rows = _host.Store.Messages(Chat.Id, before: before, limit: limit + 1);
        var items = new List<object>();
        int remaining = 2 * 1024 * 1024;
        string? cursor = null;
        bool more = rows.Count > limit;
        foreach (var row in rows.Reverse().Take(limit))
        {
            if (Visible(row.Message))
            {
                var item = Envelope(row);
                remaining -= JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
                if (remaining < 0 && items.Count > 0) { more = true; break; }
                items.Add(item);
            }
            cursor = row.Message.Id;
        }
        items.Reverse();
        return (items.ToArray(), more ? cursor : null);
    }

    private static ReadOnlyMemory<byte> Event(object value) =>
        Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(value) + "\n\n");

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> Events(LiveRun live,
        [EnumeratorCancellation] CancellationToken token)
    {
        string previous = "", previousId = "";
        await foreach (var snapshot in live.WatchAsync(token).ConfigureAwait(false))
        {
            lock (_gate)
            {
                if (!Valid()) yield break;
            }
            if (!snapshot.IsTerminal)
            {
                if (snapshot.Partial is not { Role: Role.Assistant } partial || !Visible(partial)) continue;
                string text = EvictionIndex.VisibleText(partial);
                bool delta = partial.Id == previousId && text.StartsWith(previous, StringComparison.Ordinal);
                if (text.Length == 0 || delta && text == previous) continue;
                yield return Event(new
                {
                    @object = "content", type = "text", text = delta ? text[previous.Length..] : text,
                    delta = delta || previousId != partial.Id, index = 0, msg_id = partial.Id
                });
                previous = text;
                previousId = partial.Id;
                continue;
            }

            var info = snapshot.Info;
            var final = _host.Store.Messages(Chat.Id, info.Id, limit: 32)
                .LastOrDefault(r => r.Message.Role == Role.Assistant && !r.Message.IsPartial && Visible(r.Message));
            object? item = final == null ? null : Envelope(final);
            if (item != null) yield return Event(item);
            yield return Event(new
            {
                @object = "response", id = info.Id, status = info.State.ToString().ToLowerInvariant(),
                output = item == null ? [] : new[] { item },
                error = info.State == RunState.Failed ? "The mobile turn failed." : null
            });
        }
    }

    internal async Task CloseAsync()
    {
        LiveRun? pending;
        lock (_gate)
        {
            _closed = true;
            pending = _active;
            if (pending != null) _host.Runtime.Stop(Chat.Id, pending.Snapshot.Info.Id);
        }
        if (pending != null) await pending.Completion.ConfigureAwait(false);
    }
}
