using System.Globalization;
using System.Text;

namespace QwenPaw.Loops;

/// <summary>Plain text suitable for terminal and desktop text controls.</summary>
public static class LoopText
{
    public static string Progress(LoopSession session)
    {
        var budget = session.Budget;
        var text = new StringBuilder(Safe(session.Id)).Append(" · ").AppendLine(Phase(session.Phase));
        text.Append("Objective  ").AppendLine(Safe(session.Objective));
        text.Append($"Iterations {session.Iterations}/{budget.MaxIterations}")
            .Append($" · Tokens {Usage(session.TokensUsed, budget.MaxTokens)}")
            .Append($" · Tool calls {Usage(session.ToolCalls, budget.MaxToolCalls)}")
            .Append(" · Time ").Append(session.Elapsed.ToString("g", CultureInfo.InvariantCulture));
        if (budget.Timeout is { } time) text.Append('/').Append(time.ToString("g", CultureInfo.InvariantCulture));
        text.AppendLine();
        if (session.Mode == LoopMode.Mission)
        {
            text.AppendLine($"Stories {session.PassedStories}/{session.Stories.Length} · Retries per story {budget.MaxRetriesPerStory}");
            if (session.VerificationInstructions != null)
                text.Append("Verification details  ").AppendLine(Safe(session.VerificationInstructions));
            foreach (var progress in session.Stories.OrderBy(s => s.Story.Priority))
            {
                var story = progress.Story;
                var state = progress.Passed ? "[x]" : session.CurrentStoryId == story.Id ? "[>]" : "[ ]";
                text.Append(state).Append(' ').Append(Safe(story.Id)).Append("  ").Append(Safe(story.Title))
                    .Append($" · Priority {story.Priority} · Attempts {progress.Attempts}");
                if (story.DependsOn is { Length: > 0 } dependencies)
                    text.Append(" · Requires ").AppendJoin(", ", dependencies.Select(d => Safe(d)));
                text.AppendLine();
                if (session.Phase == LoopPhase.AwaitingConfirmation)
                {
                    if (story.Description != null) text.Append("    ").AppendLine(Safe(story.Description));
                    foreach (var criterion in story.AcceptanceCriteria) text.Append("    - ").AppendLine(Safe(criterion));
                }
                else if (progress.Feedback != null)
                    text.Append("    ").AppendLine(Safe(progress.Feedback));
            }
        }
        if (session.Reason is { } reason && !session.Stories.Any(story => story.Feedback == reason))
            text.AppendLine(Safe(reason));
        if (session.PendingVerification && !session.IsTerminal)
            text.AppendLine("Verification is pending before further work.");
        if (session.Phase == LoopPhase.AwaitingConfirmation)
            text.AppendLine($"/mission confirm {Safe(session.Id)} --revision {session.Revision}");
        return text.ToString().TrimEnd();
    }

    public static string History(IEnumerable<LoopSession> sessions)
    {
        var text = new StringBuilder();
        foreach (var session in sessions)
        {
            text.Append(session.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))
                .Append(" · ").Append(Safe(session.Id)).Append(" · ").Append(Phase(session.Phase));
            if (session.Mode == LoopMode.Mission) text.Append($" · Stories {session.PassedStories}/{session.Stories.Length}");
            text.Append($" · Iterations {session.Iterations}/{session.Budget.MaxIterations}")
                .Append(" · ").AppendLine(Safe(session.Objective, 120));
        }
        return text.Length == 0 ? "No loop history for this chat." : text.ToString().TrimEnd();
    }

    public static string Help(LoopMode mode)
    {
        var prefix = mode == LoopMode.Goal ? "/goal" : "/mission";
        var description = mode == LoopMode.Goal
            ? "/goal <objective>  Work toward a verified result."
            : """
              /mission <objective> [--verify "instructions"] [--max-retries N]  Propose a plan for review.
              /mission confirm <id> --revision N  Confirm the displayed plan. The host still controls tool approvals.
              """;
        return description + "\n" + $"""
            {prefix} status [id]   Show progress
            {prefix} list          List sessions in this chat
            {prefix} run [id]      Start a ready session
            {prefix} pause [id]    Pause before further work
            {prefix} resume [id]   Resume with optional budget changes
            {prefix} cancel [id]   End a session permanently
            Start and resume options include --max-iterations, --max-tokens, --max-tool-calls and --timeout-seconds.
            Use -- before literal task text containing options or a reserved action name.
            """;
    }

    private static string Usage(long used, long limit) => limit > 0 ? $"{used}/{limit}" : $"{used}/unlimited";

    private static string Phase(LoopPhase phase) => phase switch
    {
        LoopPhase.AwaitingConfirmation => "Awaiting confirmation",
        LoopPhase.BudgetExhausted => "Budget exhausted",
        _ => phase.ToString()
    };

    private static string Safe(string value, int limit = int.MaxValue)
    {
        var text = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (text.Length >= limit) return text.Append('…').ToString();
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                text.Append($"\\u{{{rune.Value:X}}}");
            else
                text.Append(rune);
        }
        return text.ToString();
    }
}
