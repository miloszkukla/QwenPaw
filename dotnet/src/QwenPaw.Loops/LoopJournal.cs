using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Loops;

public sealed partial class LoopService
{
    private readonly IPawStore _store;
    private readonly TimeProvider _clock;
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private sealed record Slot(LoopSession Session, string? Runner = null, DateTimeOffset? ActiveSince = null);
    private sealed record Journal(string Owner, List<Slot> Entries);

    public LoopService(IPawStore store, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? TimeProvider.System;
    }

    private static string Owner(ChatSpec chat) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        chat.Id,
        chat.StorageId,
        chat.AgentId,
        chat.UserId,
        chat.Channel,
        chat.SessionId,
        Created = chat.CreatedAt.UtcTicks
    })));

    private T Access<T>(string chatId, Func<ChatSpec, List<Slot>, T> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        var key = "loops:" + chatId;
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chatId)));
        using var gate = new Mutex(false, "QwenPaw.Loops.Journal." + suffix, ProfileSynchronization.Scope);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Loop journal is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var chat = _store.GetChat(chatId) ?? throw new KeyNotFoundException("Chat not found.");
            var owner = Owner(chat);
            var prior = _store.Setting(key);
            var journal = prior == null ? null : JsonSerializer.Deserialize<Journal>(prior, Json);
            if (journal?.Owner != owner) journal = new(owner, []);
            var entries = journal.Entries;
            var before = entries.ToArray();
            for (int i = 0; i < entries.Count; i++)
            {
                var slot = entries[i];
                if (slot.Session.ChatId != chat.Id || slot.Session.AgentId != chat.AgentId)
                    throw new InvalidDataException("Loop ownership does not match the chat.");
                if (slot.Runner != null && !RunnerLease.Alive(slot.Runner)) entries[i] = Interrupted(slot);
            }
            var result = action(chat, entries);
            if (!before.SequenceEqual(entries))
            {
                if (_store.GetChat(chatId) is not { } current || Owner(current) != owner)
                    throw new InvalidOperationException("The owning chat changed during the operation.");
                _store.SetSetting(key, JsonSerializer.Serialize(journal, Json));
            }
            return result;
        }
        finally { gate.ReleaseMutex(); }
    }

    private Slot Edit(string chatId, string id, Func<Slot, Slot> change) => Access(chatId, (_, entries) =>
    {
        int index = Find(entries, id);
        return entries[index] = change(entries[index]);
    });

    private static int Find(List<Slot> list, string id)
    {
        int index = list.FindIndex(e => e.Session.Id == id);
        return index >= 0 ? index : throw new KeyNotFoundException("No matching loop for this chat.");
    }

    private static string Clip(string value, int limit)
    {
        if (value.Length <= limit) return value;
        int end = char.IsHighSurrogate(value[limit - 2]) ? limit - 2 : limit - 1;
        return value[..end] + "…";
    }

    private static LoopSession Elapsed(Slot slot, DateTimeOffset now)
    {
        var session = slot.Session;
        if (slot.ActiveSince is not { } since || since >= now) return session;
        return session with { Elapsed = session.Elapsed + (now - since) };
    }

    private Slot Move(Slot from, LoopSession session, LoopPhase phase, string? reason = null,
        string? runner = null, bool countTime = false)
    {
        var now = _clock.GetUtcNow();
        var elapsed = Elapsed(from, now).Elapsed;
        var step = new LoopEvent(now, phase, session.Iterations, session.CurrentStoryId,
            reason == null ? null : Clip(reason, 320), session.TokensUsed, session.ToolCalls);
        return new(session with
        {
            Phase = phase,
            Reason = reason,
            UpdatedAt = now,
            Revision = from.Session.Revision + 1,
            Elapsed = elapsed,
            Events = [.. session.Events.TakeLast(199), step]
        }, runner, countTime ? now : null);
    }

    private Slot Interrupted(Slot previous)
    {
        var session = previous.Session;
        if (session.IsTerminal || session.Phase is LoopPhase.Paused or LoopPhase.Blocked or LoopPhase.BudgetExhausted)
            return previous with { Runner = null, ActiveSince = null };
        if (session.Phase == LoopPhase.Planning)
            return Move(previous, session, LoopPhase.Failed, "Planning was interrupted before a plan was saved.");
        return Move(previous, session, LoopPhase.Paused, "Interrupted. Resume to verify pending work before retrying.");
    }

    // Only the lifetime of the named handle matters. No thread-affine mutex ownership spans an await.
    private sealed class RunnerLease : IDisposable
    {
        private const string Prefix = "QwenPaw.Loops.Run.";
        private static readonly ConcurrentDictionary<string, CancellationTokenSource> Signals = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Mutex _presence;

        internal RunnerLease()
        {
            _presence = new Mutex(false, Prefix + Id, ProfileSynchronization.Scope);
            Signals[Id] = _stop;
        }

        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal CancellationToken Token => _stop.Token;

        internal static bool Alive(string id)
        {
            if (!Guid.TryParseExact(id, "N", out _)) return false;
            if (Signals.ContainsKey(id)) return true;
            if (!Mutex.TryOpenExisting(Prefix + id, ProfileSynchronization.Scope, out var presence)) return false;
            presence.Dispose();
            return true;
        }

        internal static void Stop(string id)
        {
            if (!Signals.TryGetValue(id, out var source)) return;
            try { _ = source.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Signals.TryRemove(Id, out _);
            _presence.Dispose();
            _stop.Dispose();
        }
    }
}
