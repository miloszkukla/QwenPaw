using System.Collections.Concurrent;
using QwenPaw.Core;

namespace QwenPaw.Modes;

/// <summary>One current workflow per immutable chat. The caller must authorize the chat and every host operation.</summary>
public sealed partial class ModeService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Running = new(StringComparer.Ordinal);
    private readonly ModeJournal _journal;
    private readonly TimeProvider _clock;

    public ModeService(IPawStore store, TimeProvider? clock = null)
    {
        _journal = new(store);
        _clock = clock ?? TimeProvider.System;
    }

    private ModeSession Stamp(ModeSession s, string detail, string? attemptId = null, ModePhase? phase = null)
    {
        var now = _clock.GetUtcNow();
        var entry = new ModeEvent(now, phase ?? s.Phase, s.Status, s.Iterations, attemptId, detail);
        return s with
        {
            UpdatedAt = now, Revision = checked(s.Revision + 1),
            Events = [.. s.Events.TakeLast(199), entry]
        };
    }

    public ModeSession Start(string chatId, ModeCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Action != "start" || command.Objective == null)
            throw new ArgumentException("Expected a start command.", nameof(command));
        return Start(chatId, command.Mode, command.Objective, command.Options);
    }

    public ModeSession Start(string chatId, WorkflowMode mode, string objective, ModeOptions? options = null)
    {
        options ??= new();
        ModeGuidance.Validate(mode, objective, options);
        var phase = ModeRules.Initial(mode);
        return _journal.Access<ModeSession>(chatId, (chat, previous) =>
        {
            if (previous != null && (previous.Runner != null || !previous.Session.IsTerminal ||
                previous.Session.Pending != null))
                throw new InvalidOperationException("Settle the previous workflow before starting another.");
            var session = new ModeSession(Guid.NewGuid().ToString("N"), chat.Id, chat.AgentId,
                mode, objective, options, phase) { CreatedAt = _clock.GetUtcNow() };
            session = Stamp(session, "Workflow created.");
            return (new(session), session);
        });
    }

    public ModeSession? Status(string chatId) =>
        _journal.Access<ModeSession?>(chatId, (_, slot) => (slot, slot?.Session));

    private static ModeSlot Require(ModeSlot? slot, string id, long? revision = null)
    {
        if (slot == null || slot.Session.Id != id) throw new KeyNotFoundException("Workflow not found in this chat.");
        if (revision != null && slot.Session.Revision != revision)
            throw new InvalidOperationException("The workflow changed. Review its current state.");
        return slot;
    }

    private ModeSession Change(string chatId, string id, Func<ModeSlot, ModeSlot> edit)
    {
        return _journal.Access<ModeSession>(chatId, (_, current) =>
        {
            var next = edit(Require(current, id));
            return (next, next.Session);
        });
    }

    public ModeSession Pause(string chatId, string id) => Interrupt(chatId, id, false);
    public ModeSession Cancel(string chatId, string id) => Interrupt(chatId, id, true);

    private ModeSession Interrupt(string chatId, string id, bool cancel)
    {
        string? runner = null;
        var result = Change(chatId, id, slot =>
        {
            var s = slot.Session;
            if (s.IsTerminal) return slot;
            runner = slot.Runner;
            string reason = cancel ? "Cancelled by owner." : "Paused by owner.";
            var status = cancel ? ModeStatus.Cancelled : RestingStatus(s);
            return slot with { Session = Stamp(s with { Status = status, Reason = reason }, reason, s.Pending?.Id) };
        });
        if (runner != null && Running.TryGetValue(runner, out var source))
        {
            try { _ = source.CancelAsync(); }
            catch (ObjectDisposedException) { /* Already drained. */ }
        }
        return result;
    }

    private static ModeStatus RestingStatus(ModeSession s) =>
        s.Pending != null ? ModeStatus.NeedsReconciliation :
        s.PendingIntegration ? ModeStatus.AwaitingIntegration : ModeStatus.Paused;

    public ModeSession Resume(string chatId, string id, long revision) => Change(chatId, id, slot =>
    {
        var s = Require(slot, id, revision).Session;
        if (slot.Runner != null || s.Status is not (ModeStatus.Paused or ModeStatus.AwaitingIntegration
            or ModeStatus.NeedsReconciliation))
            throw new InvalidOperationException("Workflow is not available for resume.");
        return new(Stamp(s with { Status = ModeStatus.Ready, Reason = null }, "Resume authorized.", s.Pending?.Id));
    });

    /// <summary>Forget a terminal workflow after explicit review of any unresolved attempt and its children.</summary>
    public void Reset(string chatId, string id, long revision, string? reviewedAttemptId = null,
        string[]? settledChildIds = null) =>
        _journal.Access<bool>(chatId, (_, current) =>
        {
            var slot = Require(current, id, revision);
            var s = slot.Session;
            if (slot.Runner != null || !s.IsTerminal || reviewedAttemptId != s.Pending?.Id ||
                !SameIds(s.Pending?.ChildIds ?? [], settledChildIds ?? []))
                throw new InvalidOperationException("Cancel, drain and review outstanding child work before reset.");
            return (null, true);
        });

    private static bool SameIds(string[] expected, string[] actual) =>
        expected.Length == actual.Length && expected.Order(StringComparer.Ordinal)
            .SequenceEqual(actual.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private void Record(string chatId, string id, string runner, string attemptId, string item, bool fork)
    {
        if (string.IsNullOrWhiteSpace(item) || item.Length > 256 || item != item.Trim() || item.Any(char.IsControl))
            throw new ArgumentException("A bounded, nonempty identity is required.", nameof(item));
        Change(chatId, id, slot =>
        {
            // A cancellation can race the receipt of a host-created task. Retain the receipt until the callback drains.
            var s = slot.Session;
            if (slot.Runner != runner || s.Pending is not { } pending || pending.Id != attemptId)
                throw new InvalidOperationException("Stale workflow attempt.");
            var list = fork ? pending.ForkIds : pending.ChildIds;
            if (list.Contains(item, StringComparer.Ordinal)) return slot;
            if (list.Length >= 10) throw new InvalidOperationException("Attempt registration limit reached.");
            var updated = fork ? pending with { ForkIds = [.. list, item] } :
                pending with { ChildIds = [.. list, item] };
            return slot with { Session = s with
            {
                Pending = updated, UpdatedAt = _clock.GetUtcNow(), Revision = checked(s.Revision + 1)
            } };
        });
    }
}
