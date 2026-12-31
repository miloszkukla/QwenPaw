using QwenPaw.Loops;
using static QwenPaw.Modes.ModePhase;

namespace QwenPaw.Modes;

internal static partial class ModeRules
{
    private static ModeSession Ralph(ModeSession s, ModeReport report, bool retry)
    {
        switch (s.Phase)
        {
            case Prd:
                if (retry) return Move(s, Prd);
                return NextStory(s with { Stories = SnapshotPlan(report.Stories!) });
            case Story:
                s = ChangeStory(s, s.StoryId!, p => p with { Feedback = report.Evidence });
                return Move(s, retry ? Story : Verify);
            case Verify:
                s = ChangeStory(s, s.StoryId!, p => p with { Passed = !retry, Feedback = report.Evidence });
                return retry ? Move(s, Story) : NextStory(s);
            case Review:
                if (!retry) return Move(s, s.Options.NoDeslop ? Completed : Cleanup);
                s = ChangeStory(s, report.StoryId!, p => p with { Passed = false, Feedback = report.Evidence });
                return NextStory(s);
            case Cleanup:
                return Move(s, retry ? Cleanup : Completed);
            default:
                throw InvalidState();
        }
    }

    private static bool ValidRalphPhase(ModeSession s)
    {
        if (s.Stories == null) return false;
        if (s.Phase == Prd) return s.Stories.Length == 0 && s.StoryId == null;
        if (s.Stories.Length is 0 or > 100 ||
            s.Stories.Any(p => p?.Story == null || p.Attempts < 0 || p.Attempts > s.Iterations ||
                p.Passed && p.Attempts == 0 || !Identifier(p.Story.Id)) ||
            s.Stories.Select(p => p.Story.Id).Distinct(StringComparer.Ordinal).Count() != s.Stories.Length)
            return false;
        if (s.Phase is Review or Cleanup)
            return s.StoryId == null && s.Stories.All(p => p.Passed) && (s.Phase != Cleanup || !s.Options.NoDeslop);
        if (s.Phase is not (Story or Verify) || Eligible(s.Stories) is not { } current)
            return false;
        return s.StoryId == current.Story.Id &&
            (current.Attempts > 0 || s.Phase == Story && s.Status == ModeStatus.Ready);
    }

    private static ModeSession ChangeStory(ModeSession s, string id, Func<StoryProgress, StoryProgress> change) =>
        s with { Stories = s.Stories.Select(p => p.Story.Id == id ? change(p) : p).ToArray() };

    private static ModeSession NextStory(ModeSession s)
    {
        var story = Eligible(s.Stories);
        if (story != null)
            return Move(s with { StoryId = story.Story.Id }, Story);
        if (!s.Stories.All(p => p.Passed))
            throw InvalidState();
        return Move(s with { StoryId = null }, Review);
    }

    private static StoryProgress? Eligible(StoryProgress[] stories)
    {
        var passed = stories.Where(p => p.Passed).Select(p => p.Story.Id).ToHashSet(StringComparer.Ordinal);
        // MinBy keeps declaration order for equal priorities.
        return stories.Where(p => !p.Passed && p.Story.DependsOn?.All(passed.Contains) != false)
            .MinBy(p => p.Story.Priority);
    }

    private static StoryProgress[] SnapshotPlan(MissionStory[] stories)
    {
        if (stories.Length is < 1 or > 100)
            throw new InvalidDataException("A Ralph plan requires 1 to 100 stories.");

        var saved = new StoryProgress[stories.Length];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < stories.Length; i++)
        {
            var story = stories[i];
            if (story == null || !Identifier(story.Id) || !ids.Add(story.Id) || story.Priority < 1 ||
                !Text(story.Title, 500) || story.Description?.Length > 8000 ||
                story.AcceptanceCriteria is not { Length: > 0 and <= 32 } || story.DependsOn is { Length: > 100 })
                throw new InvalidDataException("Invalid Ralph story or duplicate story ID.");

            var criteria = story.AcceptanceCriteria.ToArray();
            var dependencies = story.DependsOn?.ToArray();
            if (criteria.Any(c => !Text(c, 2000)) ||
                dependencies != null && (dependencies.Any(d => !Identifier(d)) ||
                    dependencies.Distinct(StringComparer.Ordinal).Count() != dependencies.Length))
                throw new InvalidDataException("Invalid acceptance criteria or story dependencies.");
            saved[i] = new StoryProgress(story with { AcceptanceCriteria = criteria, DependsOn = dependencies });
        }

        // Validate the full dependency graph before allowing even one executor to run.
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        while (reachable.Count != saved.Length)
        {
            int before = reachable.Count;
            foreach (var progress in saved)
                if (progress.Story.DependsOn?.All(reachable.Contains) != false)
                    reachable.Add(progress.Story.Id);
            if (reachable.Count == before)
                throw new InvalidDataException("Missing or circular Ralph story dependency.");
        }
        return saved;
    }

    private static bool Identifier(string? id) => id is { Length: > 0 and <= 80 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
