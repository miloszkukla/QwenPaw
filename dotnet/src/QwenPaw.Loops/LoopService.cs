namespace QwenPaw.Loops;

public sealed partial class LoopService
{
    public LoopSession? Status(string chatId, string? loopId = null) => Access<LoopSession?>(chatId, (_, entries) =>
    {
        var slot = loopId == null ? entries.LastOrDefault(Active) ?? entries.LastOrDefault() :
            entries.FirstOrDefault(e => e.Session.Id == loopId);
        return slot == null ? null : Elapsed(slot, _clock.GetUtcNow());
    });

    public IReadOnlyList<LoopSession> List(string chatId) => Access(chatId, (_, entries) =>
        entries.Select(e => Elapsed(e, _clock.GetUtcNow())).Reverse().ToArray());

    public LoopSession CreateGoal(string chatId, string objective, LoopBudget? budget = null) =>
        Register(chatId, objective, LoopMode.Goal, budget, [], null).Session;

    public LoopSession CreateMission(string chatId, string objective, IReadOnlyList<MissionStory> stories,
        string? verificationInstructions = null, LoopBudget? budget = null) =>
        Register(chatId, objective, LoopMode.Mission, budget, ValidateStories(stories), verificationInstructions).Session;

    private Slot Register(string chatId, string objective, LoopMode mode, LoopBudget? budget, StoryProgress[] stories,
        string? instructions, string? planningRunner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);
        if (objective.Length > 32000) throw new ArgumentException("Objective exceeds 32,000 characters.");
        if (instructions is { Length: > 4000 }) throw new ArgumentException("Verification instructions exceed 4,000 characters.");
        var limits = ValidateBudget(mode, budget ?? new());
        return Access(chatId, (chat, entries) =>
        {
            if (chat.Archived) throw new InvalidOperationException("Restore this archived chat before starting a loop.");
            if (entries.Any(Active)) throw new InvalidOperationException("This chat already has an active loop.");
            var now = _clock.GetUtcNow();
            var id = $"{mode.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}";
            var session = new LoopSession(id, chat.Id, chat.AgentId, mode, objective.Trim(), limits, now, now)
            {
                Stories = stories,
                VerificationInstructions = instructions
            };
            var phase = planningRunner != null ? LoopPhase.Planning :
                mode == LoopMode.Mission ? LoopPhase.AwaitingConfirmation : LoopPhase.Ready;
            var slot = Move(new(session), session, phase, runner: planningRunner, countTime: planningRunner != null);
            entries.Add(slot);
            return slot;
        });
    }

    private static bool Active(Slot slot) => slot.Runner != null || slot.Session.Phase is
        LoopPhase.Planning or LoopPhase.AwaitingConfirmation or LoopPhase.Ready or LoopPhase.Working or LoopPhase.Verifying;

    public LoopSession ConfirmMission(string chatId, string loopId, long? expectedRevision = null) =>
        Edit(chatId, loopId, slot =>
        {
            var session = slot.Session;
            if (session.Mode != LoopMode.Mission || session.Phase != LoopPhase.AwaitingConfirmation ||
                slot.Runner != null || session.Stories.Length == 0)
                throw new InvalidOperationException("This mission is not awaiting confirmation.");
            if (expectedRevision != null && expectedRevision != session.Revision)
                throw new InvalidOperationException("The mission changed. Review the current plan.");
            return Move(slot, session, LoopPhase.Ready, "Plan confirmed.");
        }).Session;

    public LoopSession Cancel(string chatId, string loopId) => Stop(chatId, loopId, cancel: true);
    public LoopSession Pause(string chatId, string loopId) => Stop(chatId, loopId, cancel: false);

    private LoopSession Stop(string chatId, string loopId, bool cancel)
    {
        var result = Edit(chatId, loopId, slot =>
        {
            if (slot.Session.IsTerminal) return slot;
            if (!cancel && slot.Session.Phase is not (LoopPhase.Ready or LoopPhase.Working or LoopPhase.Verifying))
                throw new InvalidOperationException("Only a confirmed loop can be paused.");
            return Move(slot, slot.Session, cancel ? LoopPhase.Cancelled : LoopPhase.Paused,
                cancel ? "Cancelled by user." : "Paused by user.", slot.Runner);
        });
        if (result.Runner != null) RunnerLease.Stop(result.Runner);
        return result.Session;
    }

    public LoopSession Resume(string chatId, string loopId, LoopBudget? budget = null) => Access(chatId, (chat, entries) =>
    {
        if (chat.Archived || entries.Any(Active))
            throw new InvalidOperationException("Restore the chat and wait for any active runner to finish.");
        int index = Find(entries, loopId);
        var prior = entries[index];
        var session = prior.Session;
        if (session.Phase is not (LoopPhase.Paused or LoopPhase.Blocked or LoopPhase.BudgetExhausted))
            throw new InvalidOperationException("This loop cannot be resumed.");
        session = session with
        {
            Budget = ValidateBudget(session.Mode, budget ?? session.Budget),
            ConsecutiveBlocks = 0
        };
        if (Exhaustion(session) is { } reason) throw new InvalidOperationException(reason);
        if (!session.PendingVerification && session.Stories.Any(s => !s.Passed && s.Attempts > session.Budget.MaxRetriesPerStory))
            throw new InvalidOperationException("Increase the story retry limit before resuming.");
        var resumed = Move(prior, session, LoopPhase.Ready, "Resumed.");
        entries.RemoveAt(index);
        entries.Add(resumed);
        return resumed.Session;
    });

    private static LoopBudget ValidateBudget(LoopMode mode, LoopBudget budget)
    {
        if (budget.MaxIterations < 1 || budget.MaxIterations > (mode == LoopMode.Mission ? 100 : 500) ||
            budget.MaxTokens < -1 || budget.MaxToolCalls < 0 || budget.MaxRetriesPerStory is < 0 or > 10 ||
            budget.Timeout is { } time && (time <= TimeSpan.Zero || time.TotalMilliseconds >= uint.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(budget), "Invalid loop budget.");
        return budget.MaxTokens < 0 ? budget with { MaxTokens = 0 } : budget;
    }

    private static string? Exhaustion(LoopSession session)
    {
        if (session.Remaining.Time == TimeSpan.Zero) return "Time budget exhausted.";
        if (session.Remaining.Tokens == 0) return "Token budget exhausted.";
        if (session.Remaining.ToolCalls == 0) return "Tool-call budget exhausted.";
        if (!session.PendingVerification && session.Remaining.Iterations == 0) return "Iteration budget exhausted.";
        return null;
    }

    internal static StoryProgress[] ValidateStories(IReadOnlyList<MissionStory> stories)
    {
        ArgumentNullException.ThrowIfNull(stories);
        if (stories.Count is < 1 or > 100) throw new ArgumentException("A mission needs 1 to 100 stories.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var saved = new List<StoryProgress>(stories.Count);
        foreach (var story in stories)
        {
            if (story == null || string.IsNullOrWhiteSpace(story.Id) || story.Id.Length > 80 ||
                story.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) || !ids.Add(story.Id))
                throw new ArgumentException("Story IDs must be unique short identifiers.");
            if (string.IsNullOrWhiteSpace(story.Title) || story.Title.Length > 500 || story.Description?.Length > 8000 ||
                story.AcceptanceCriteria is not { Length: > 0 and <= 32 } ||
                story.AcceptanceCriteria.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 2000))
                throw new ArgumentException("Provide a title and concrete acceptance criteria for every story.");
            if (story.DependsOn is { Length: > 100 } || story.DependsOn?.Any(string.IsNullOrWhiteSpace) == true)
                throw new ArgumentException("Invalid story dependency.");
            saved.Add(new(story with
            {
                AcceptanceCriteria = story.AcceptanceCriteria.ToArray(),
                DependsOn = story.DependsOn?.Distinct(StringComparer.Ordinal).ToArray()
            }));
        }

        var ready = new HashSet<string>(StringComparer.Ordinal);
        while (ready.Count < saved.Count)
        {
            int before = ready.Count;
            foreach (var progress in saved)
                if (progress.Story.DependsOn?.All(ready.Contains) != false) ready.Add(progress.Story.Id);
            if (ready.Count == before) throw new ArgumentException("Missing or circular story dependency.");
        }
        return saved.ToArray();
    }
}
