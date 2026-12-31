using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Proactive;

public sealed partial class ProactiveService
{
    private const string Setting = "proactive:v1";
    private const int MaxChats = 256;
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private sealed record Subscription(string Agent, string Owner, int Minutes, DateTimeOffset EnabledAt,
        long Handled, DateTimeOffset? LastSentAt, string[] Recent, long Attempt = 0, string? Runner = null,
        int Failures = 0, DateTimeOffset? RetryAt = null, ProactiveSuggestion? Pending = null, long Head = 0);

    private static string Owner(ChatSpec chat) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            chat.AgentId,
            chat.Id,
            chat.StorageId,
            chat.SessionId,
            chat.Channel,
            chat.UserId,
            chat.Source,
            Created = chat.CreatedAt.UtcTicks
        })));

    private T Access<T>(Func<Dictionary<string, Subscription>, T> action)
    {
        // Keep the lock entirely synchronous. Neither callback runs inside this read/modify/write.
        using var gate = new Mutex(false, "QwenPaw.Proactive.Journal.v1", ProfileSynchronization.Scope);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Proactive suggestions are busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var raw = _store.Setting(Setting);
            var entries = raw == null ? new Dictionary<string, Subscription>(StringComparer.Ordinal)
                : JsonSerializer.Deserialize<Dictionary<string, Subscription>>(raw, Json)
                    ?? throw new InvalidDataException("Missing proactive settings.");
            if (entries.Count > MaxChats || entries.Any(pair => !Valid(pair.Key, pair.Value)))
                throw new InvalidDataException("Invalid proactive settings.");
            var before = entries.ToArray();
            var value = action(entries);
            if (!before.SequenceEqual(entries))
                _store.SetSetting(Setting, entries.Count == 0 ? null : JsonSerializer.Serialize(entries, Json));
            return value;
        }
        finally { gate.ReleaseMutex(); }
    }

    private static bool Valid(string chat, Subscription? entry) =>
        !string.IsNullOrWhiteSpace(chat) && entry != null && !string.IsNullOrWhiteSpace(entry.Agent) &&
        entry.Minutes is >= 1 and <= 1440 && entry.Recent.Length <= 4 && entry.Handled >= 0 &&
        entry.Attempt >= 0 && entry.Failures is >= 0 and <= 3 &&
        (entry.Runner == null || Guid.TryParseExact(entry.Runner, "N", out _)) &&
        (entry.Pending is not { } item || item.AgentId == entry.Agent && item.ChatId == chat &&
            Guid.TryParseExact(item.Id, "N", out _) && item.Text == Suggestion(item.Text) && entry.Attempt > 0);

    private Subscription? Find(Dictionary<string, Subscription> entries, string agent, string chatId)
    {
        if (!entries.TryGetValue(chatId, out var entry) || entry.Agent != agent) return null;
        if (Local(agent, chatId) is not { } chat || entry.Owner != Owner(chat))
        {
            entries.Remove(chatId);
            Lease.Stop(entry.Runner);
            return null;
        }
        if (entry.Runner != null && !Lease.Alive(entry.Runner))
            entries[chatId] = entry = entry with { Runner = null };
        return entry;
    }

    private static Subscription Complete(Subscription entry) => entry with
    {
        Handled = Math.Max(entry.Handled, entry.Attempt),
        Attempt = 0,
        Runner = null,
        Failures = 0,
        RetryAt = null,
        Pending = null
    };

    private sealed class Lease : IDisposable
    {
        private const string Prefix = "QwenPaw.Proactive.Claim.";
        private static readonly ConcurrentDictionary<string, CancellationTokenSource> Signals = new();
        private readonly CancellationTokenSource _stop;
        private readonly Mutex _presence;

        internal Lease(CancellationToken token)
        {
            _presence = new Mutex(false, Prefix + Id, ProfileSynchronization.Scope);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Signals[Id] = _stop;
        }

        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal CancellationToken Token => _stop.Token;

        internal static bool Alive(string id)
        {
            if (Signals.ContainsKey(id)) return true;
            if (!Mutex.TryOpenExisting(Prefix + id, ProfileSynchronization.Scope, out var handle)) return false;
            handle.Dispose();
            return true;
        }

        internal static void Stop(string? id)
        {
            if (id == null || !Signals.TryGetValue(id, out var signal)) return;
            try { _ = signal.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Signals.TryRemove(Id, out _);
            _stop.Dispose();
            _presence.Dispose();
        }
    }
}
