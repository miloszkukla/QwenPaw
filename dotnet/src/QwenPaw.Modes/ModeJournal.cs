using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Modes;

internal sealed record ModeSlot(ModeSession Session, string? Runner = null);

internal sealed class ModeJournal(IPawStore store)
{
    private readonly IPawStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private sealed record Entry(string Owner, ModeSlot Slot);

    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    // Match SaveChat's immutable identity. Renames, pins and other presentation changes survive.
    private static string Owner(ChatSpec chat) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        chat.Id,
        chat.StorageId,
        chat.AgentId,
        chat.UserId,
        chat.Channel,
        chat.SessionId,
        chat.Source,
        chat.ParentChatId,
        Created = chat.CreatedAt.UtcTicks
    })));

    internal T Access<T>(string chatId, Func<ChatSpec, ModeSlot?, (ModeSlot? Slot, T Value)> edit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        ArgumentNullException.ThrowIfNull(edit);
        string key = "modes:" + chatId;
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chatId)));
        using var gate = new Mutex(false, "QwenPaw.Modes.Journal." + suffix, ProfileSynchronization.Scope);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Mode journal is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var chat = _store.GetChat(chatId) ?? throw new KeyNotFoundException("Chat not found.");
            if (chat.Id != chatId) throw new InvalidDataException("Mismatched mode chat identity.");
            string owner = Owner(chat);
            string? prior = _store.Setting(key);
            var original = prior == null ? null : Decode(prior, owner, chat);

            // Snapshot nested arrays before exposing the session. A read never normalizes stored JSON.
            string? Encode(ModeSlot? slot) => slot == null ? null : JsonSerializer.Serialize(new Entry(owner, slot), Json);
            string? before = Encode(original);
            var (next, value) = edit(chat, Recover(original));
            if (next != null) Validate(next, chat);
            string? after = Encode(next);
            if (before == after) return value;

            if (_store.Setting(key) != prior || _store.GetChat(chatId) is not { } current || Owner(current) != owner)
                throw new InvalidOperationException("The owning chat or mode journal changed during the operation.");
            _store.SetSetting(key, after);
            return value;
        }
        finally { gate.ReleaseMutex(); }
    }

    private static ModeSlot Decode(string data, string owner, ChatSpec chat)
    {
        Entry? entry;
        try { entry = JsonSerializer.Deserialize<Entry>(data, Json); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid mode journal.", ex); }
        if (entry?.Owner != owner || entry.Slot == null)
            throw new InvalidDataException("Mode journal ownership does not match the chat.");
        Validate(entry.Slot, chat);
        return entry.Slot;
    }

    private static void Validate(ModeSlot slot, ChatSpec chat)
    {
        var session = slot.Session;
        if (session == null || session.ChatId != chat.Id || session.AgentId != chat.AgentId)
            throw new InvalidDataException("Mode session ownership does not match the chat.");
        if (slot.Runner != null && !Guid.TryParseExact(slot.Runner, "N", out _) ||
            string.IsNullOrWhiteSpace(session.Id) || string.IsNullOrWhiteSpace(session.Objective) ||
            session.Options == null || !Enum.IsDefined(session.Mode) || !Enum.IsDefined(session.Phase) ||
            !Enum.IsDefined(session.Status) || session.Revision < 0 || session.Iterations < 0 ||
            session.PhaseAttempts < 0 || session.ValidationRounds < 0 || session.FixAttempts < 0 ||
            session.QaCycles < 0 || session.SameFailures < 0 ||
            session.Stories == null || session.Stories.Any(s => s?.Story == null || s.Attempts < 0 ||
                s.Story.AcceptanceCriteria.Any(string.IsNullOrWhiteSpace) ||
                s.Story.DependsOn?.Any(string.IsNullOrWhiteSpace) == true) ||
            session.Events is not { Length: <= 200 } || session.Events.Any(e => e == null || !Enum.IsDefined(e.Status) ||
                !Enum.IsDefined(e.Phase) || e.Iteration < 0) || session.Attempts is not { Length: <= 60 })
            throw new InvalidDataException("Invalid mode session.");

        static bool ValidReceipts(string[] ids) => ids is { Length: <= 10 } &&
            ids.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && id == id.Trim() &&
                !id.Any(char.IsControl)) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Length;

        bool ValidAttempt(ModeAttempt attempt) => attempt != null && !string.IsNullOrWhiteSpace(attempt.Id) &&
            Enum.IsDefined(attempt.Phase) && attempt.InputRevision >= 0 && attempt.InputRevision <= session.Revision &&
            attempt.Number >= 0 && ValidReceipts(attempt.ChildIds) && ValidReceipts(attempt.ForkIds);

        if (session.Pending != null && !ValidAttempt(session.Pending) ||
            session.LastAttempt != null && !ValidAttempt(session.LastAttempt) ||
            !session.Attempts.All(ValidAttempt) ||
            session.Attempts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != session.Attempts.Length)
            throw new InvalidDataException("Invalid mode attempt.");
    }

    private static ModeSlot? Recover(ModeSlot? slot)
    {
        if (slot?.Runner == null || ModeRunner.Alive(slot.Runner)) return slot;
        var session = slot.Session;
        if (session.Revision == long.MaxValue) throw new InvalidDataException("Invalid mode revision.");
        session = session with { Revision = session.Revision + 1 };
        if (session.IsTerminal) return new(session);
        return new(session with
        {
            Status = session.Pending == null ? ModeStatus.Paused : ModeStatus.NeedsReconciliation,
            Reason = session.Pending == null
                ? "The runner stopped. Resume the workflow to continue."
                : "The runner stopped during an attempt. Reconcile its outcome before continuing."
        });
    }
}
