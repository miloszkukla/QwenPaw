namespace QwenPaw.Pet;

/// <summary>A display-only snapshot. No chat, run or approval identifiers are exposed.</summary>
public sealed record PetSnapshot(
    PetState State, PetFrame Frame, string Bubble, bool IsRunning, int PendingApprovals,
    PetEvent Event, int NextUpdateMilliseconds);

/// <summary>
/// Thread-safe, in-memory lifecycle for one signed-in profile. The host supplies explicit events
/// and polls snapshots. There are no background threads, timers, callbacks or external actions.
/// </summary>
public sealed class PetController : IDisposable
{
    public const int MaximumChats = 128;
    public const int MaximumApprovalsPerRun = 128;
    private const int ReceivedHold = 1500;
    private readonly object gate = new();
    private readonly Dictionary<string, Run> chats = new(StringComparer.Ordinal);
    private readonly TimeProvider clock;
    private readonly long origin;
    private long nextRun;
    private bool reduced;
    private bool notifications = true;
    private bool disposed;

    public PetController(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        origin = this.clock.GetTimestamp();
    }

    public bool ReducedMotion
    {
        get { lock (gate) { Check(); return reduced; } }
        set { lock (gate) { Check(); reduced = value; } }
    }

    public bool NotificationsEnabled
    {
        get { lock (gate) { Check(); return notifications; } }
        set { lock (gate) { Check(); notifications = value; } }
    }

    /// <summary>Starts a new generation for one chat, invalidating all its older run tokens.</summary>
    public long BeginRun(string chatId)
    {
        ValidateId(chatId, nameof(chatId));
        lock (gate)
        {
            Check();
            if (!chats.ContainsKey(chatId) && chats.Count == MaximumChats)
            {
                var old = chats.Where(pair => !pair.Value.Active).OrderBy(pair => pair.Value.Changed).FirstOrDefault();
                if (old.Key is null)
                    throw new InvalidOperationException("The pet is already tracking the maximum number of active chats.");
                chats.Remove(old.Key);
            }
            var run = new Run(checked(++nextRun), Now());
            chats[chatId] = run;
            return run.Id;
        }
    }

    /// <summary>
    /// Applies an event to the matching active generation. Sequence zero uses arrival order.
    /// Positive sequence numbers must increase. False indicates stale, duplicate or blocked input.
    /// This method observes approval decisions and cannot authorize a tool.
    /// </summary>
    public bool Apply(string chatId, long runId, PetEvent kind, string? approvalId = null, long sequence = 0)
    {
        ValidateId(chatId, nameof(chatId));
        if (approvalId is not null)
            ValidateId(approvalId, nameof(approvalId));
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        lock (gate)
        {
            Check();
            if (!chats.TryGetValue(chatId, out var run) || !run.Active || run.Id != runId ||
                (sequence > 0 && sequence <= run.Sequence))
                return false;
            var now = Now();
            run.Advance(now);
            if (sequence > 0)
                run.Sequence = sequence;
            if (kind is PetEvent.Done or PetEvent.Cancelled or PetEvent.Error)
            {
                run.Active = false;
                run.Pending.Clear();
                run.Resolved.Clear();
                run.Show(kind, now);
                return true;
            }

            var key = approvalId ?? "";
            switch (kind)
            {
                case PetEvent.ApprovalPending:
                    if (run.Resolved.Contains(key) || run.Pending.Contains(key))
                        return false;
                    if (run.Pending.Count + run.Resolved.Count >= MaximumApprovalsPerRun)
                        return false;
                    run.Pending.Add(key);
                    break;
                case PetEvent.ApprovalApproved or PetEvent.ApprovalDenied or
                    PetEvent.ApprovalTimedOut or PetEvent.ApprovalResolved:
                    if (!run.Pending.Remove(key))
                    {
                        // Remember an explicit resolution delivered before the corresponding
                        // pending event without clearing any other approval in this run.
                        if (key.Length > 0 && run.Pending.Count + run.Resolved.Count < MaximumApprovalsPerRun)
                            run.Resolved.Add(key);
                        return false;
                    }
                    if (key.Length > 0)
                        run.Resolved.Add(key);
                    if (run.Pending.Count > 0)
                        return true;
                    break;
                case PetEvent.ApprovalBulkCancel:
                    if (run.Pending.Count == 0)
                        return false;
                    foreach (var item in run.Pending)
                        if (item.Length > 0)
                            run.Resolved.Add(item);
                    run.Pending.Clear();
                    break;
                case PetEvent.Received or PetEvent.Idle:
                    return false;
                default:
                    if (run.Pending.Count > 0)
                        return false;
                    if (kind == PetEvent.Running && run.Event == PetEvent.Received)
                        return true; // Advance switches to Running after the received hold.
                    if (kind == PetEvent.FirstToken)
                    {
                        if (run.SeenFirstToken)
                            return false;
                        run.SeenFirstToken = true;
                    }
                    break;
            }
            run.Show(kind, now);
            return true;
        }
    }

    /// <summary>Reads the current pose without allocating chat state for unknown or closed chats.</summary>
    public PetSnapshot Snapshot(string chatId)
    {
        ValidateId(chatId, nameof(chatId));
        lock (gate)
        {
            Check();
            var now = Now();
            chats.TryGetValue(chatId, out var run);
            run?.Advance(now);
            var kind = run?.Event ?? PetEvent.Idle;
            var state = PetAnimation.StateFor(kind);
            var elapsed = Math.Max(0, now - (run?.PoseSince ?? 0));
            var frame = PetAnimation.FrameAt(state, TimeSpan.FromTicks(elapsed * TimeSpan.TicksPerMillisecond), reduced);
            var next = frame.DelayMilliseconds;
            if (run?.Deadline is { } deadline)
            {
                var remaining = (int)Math.Clamp(deadline - now, 1, int.MaxValue);
                next = next == 0 ? remaining : Math.Min(next, remaining);
            }
            return new PetSnapshot(state, frame, notifications ? PetAnimation.Caption(kind) : "",
                run?.Active ?? false, run?.Pending.Count ?? 0, kind, next);
        }
    }

    public bool Forget(string chatId)
    {
        ValidateId(chatId, nameof(chatId));
        lock (gate)
        {
            Check();
            return chats.Remove(chatId);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            Check();
            chats.Clear();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            chats.Clear();
            disposed = true;
        }
    }

    private long Now() => Math.Max(0, clock.GetElapsedTime(origin).Ticks / TimeSpan.TicksPerMillisecond);

    private void Check() => ObjectDisposedException.ThrowIf(disposed, this);

    private static void ValidateId(string id, string parameter)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl))
            throw new ArgumentException("Expected a non-empty local identifier up to 256 characters.", parameter);
    }

    private sealed class Run(long id, long now)
    {
        public long Id { get; } = id;
        public bool Active { get; set; } = true;
        public long Sequence { get; set; }
        public bool SeenFirstToken { get; set; }
        public HashSet<string> Pending { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Resolved { get; } = new(StringComparer.Ordinal);
        public PetEvent Event { get; private set; } = PetEvent.Received;
        public long Changed { get; private set; } = now;
        public long PoseSince { get; private set; } = now;
        public long? Deadline { get; private set; } = now + ReceivedHold;

        public void Advance(long time)
        {
            if (Deadline is { } due && time >= due)
                Show(Active ? PetEvent.Running : PetEvent.Idle, due);
        }

        public void Show(PetEvent kind, long time)
        {
            if (PetAnimation.StateFor(kind) != PetAnimation.StateFor(Event))
                PoseSince = time;
            Event = kind;
            Changed = time;
            Deadline = kind switch
            {
                PetEvent.Done => time + 3500,
                PetEvent.Cancelled or PetEvent.ApprovalDenied => time + 1200,
                PetEvent.Error => time + 2500,
                PetEvent.ApprovalTimedOut or PetEvent.ApprovalApproved => time + 1500,
                PetEvent.ApprovalBulkCancel or PetEvent.ApprovalResolved => time + 900,
                _ => null
            };
        }
    }
}
