using System.Text;
using System.Text.Json;

namespace QwenPaw.CloudPlans;

internal static class PrdEdits
{
    internal const int MaxStories = 64;
    private const int MaxCriteria = 24;

    internal static CloudPlan Apply(CloudPlan plan, JsonElement args)
    {
        var operation = args.Required("operation").Read("operation", 24).ToLowerInvariant();
        PrdDocument document;
        switch (operation)
        {
            case "create":
                if (plan.Prd != null) throw new InvalidOperationException("The PRD already exists. Edit its stories.");
                args.Fields("operation", "project", "description", "branch_name", "stories");
                var project = args.Required("project").Read("project", 128);
                var stories = args.Required("stories").Decode();
                stories.Array("stories", 1, MaxStories);
                string? branch = args.TryGetProperty("branch_name", out var label)
                    ? label.Read("branch_name", 160, blank: true) : null;
                document = new(project, string.IsNullOrEmpty(branch) ? Branch(project) : branch,
                    args.Required("description").Read("description", 4000, multiline: true),
                    stories.EnumerateArray().Select(Story).ToArray());
                break;
            case "add":
                args.Fields("operation", "story");
                document = Existing(plan);
                document = document with { UserStories = [.. document.UserStories, Story(args.Required("story").Decode())] };
                break;
            case "update":
                args.Fields("operation", "story_id", "fields");
                document = Existing(plan);
                string id = args.Required("story_id").Read("story_id", 6);
                int index = Array.FindIndex(document.UserStories, s => s.Id == id);
                if (index < 0) throw new ArgumentException("Story not found.");
                var edited = document.UserStories.ToArray();
                edited[index] = Update(edited[index], args.Required("fields").Decode());
                document = document with { UserStories = edited };
                break;
            case "delete":
                args.Fields("operation", "story_ids");
                document = Existing(plan);
                var ids = args.Required("story_ids").Decode();
                ids.Array("story_ids", 1, MaxStories);
                var removed = Targets(document, ids.EnumerateArray().Select(v => v.Read("story ID", 6)).ToArray());
                document = document with { UserStories = document.UserStories.Where(s => !removed.Contains(s.Id)).ToArray() };
                break;
            case "mark_passed":
                throw new InvalidOperationException("Only the owner can mark stories passed in the UI or CLI.");
            default:
                throw new ArgumentException("Choose create, add, update or delete.");
        }
        Validate(document);
        return plan with { Operation = operation, Prd = document, PrdRevision = plan.Revision + 1 };
    }

    private static PrdDocument Existing(CloudPlan plan) =>
        plan.Prd ?? throw new InvalidOperationException("Create a PRD before editing stories.");

    private static PrdStory Story(JsonElement story)
    {
        story.Fields("id", "title", "description", "acceptanceCriteria", "priority", "passes", "notes");
        if (story.TryGetProperty("passes", out var passed) && passed.ValueKind != JsonValueKind.False)
            throw new ArgumentException("New stories must start with passes=false.");
        return new(story.Required("id").Read("id", 6), story.Required("title").Read("title", 180),
            story.Required("description").Read("description", 4000, multiline: true),
            Criteria(story.Required("acceptanceCriteria")), Priority(story.Required("priority")),
            Notes: story.TryGetProperty("notes", out var notes) ? notes.Read("notes", 2000, true, true) : "");
    }

    private static PrdStory Update(PrdStory original, JsonElement fields)
    {
        fields.Fields("title", "description", "acceptanceCriteria", "priority", "notes");
        var updated = original with
        {
            Title = fields.TryGetProperty("title", out var t) ? t.Read("title", 180) : original.Title,
            Description = fields.TryGetProperty("description", out var d)
                ? d.Read("description", 4000, multiline: true) : original.Description,
            AcceptanceCriteria = fields.TryGetProperty("acceptanceCriteria", out var a) ? Criteria(a) : original.AcceptanceCriteria,
            Priority = fields.TryGetProperty("priority", out var p) ? Priority(p) : original.Priority,
            Notes = fields.TryGetProperty("notes", out var n) ? n.Read("notes", 2000, true, true) : original.Notes
        };
        if (updated.AcceptanceCriteria.SequenceEqual(original.AcceptanceCriteria) &&
            updated with { AcceptanceCriteria = original.AcceptanceCriteria } == original)
            throw new ArgumentException("Supply at least one changed field.");
        return updated with { Passes = false };
    }

    private static int Priority(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int priority) && priority >= 1
            ? priority : throw new ArgumentException("Priority must be a positive integer.");

    private static string[] Criteria(JsonElement value)
    {
        value.Array("acceptanceCriteria", 1, MaxCriteria);
        return value.EnumerateArray().Select(c => c.Read("criterion", 512, multiline: true)).ToArray();
    }

    internal static HashSet<string> Targets(PrdDocument document, IReadOnlyList<string> storyIds)
    {
        if (storyIds is not { Count: > 0 and <= MaxStories })
            throw new ArgumentException("Select one or more stories.");
        HashSet<string> unique = new(StringComparer.Ordinal);
        foreach (var id in storyIds)
            if (!unique.Add(id) || !document.UserStories.Any(s => s.Id == id))
                throw new ArgumentException("Select distinct, existing story IDs.");
        return unique;
    }

    private static string Branch(string project)
    {
        StringBuilder slug = new();
        bool separator = false, previousLower = false;
        foreach (var rune in project.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                separator = true;
                continue;
            }
            if (slug.Length > 0 && (separator || previousLower && Rune.IsUpper(rune))) slug.Append('-');
            slug.Append(Rune.ToLowerInvariant(rune));
            previousLower = Rune.IsLower(rune) || Rune.IsDigit(rune);
            separator = false;
        }
        return "mission/" + (slug.Length == 0 ? "project" : slug.ToString());
    }

    internal static void Validate(PrdDocument document)
    {
        PlanInput.Check(document.Project, "project", 128);
        PlanInput.Check(document.Description, "description", 4000, multiline: true);
        string branch = PlanInput.Check(document.BranchName, "branch_name", 160);
        if (!branch.StartsWith("mission/", StringComparison.Ordinal) || branch.Length == 8 ||
            branch[8] == '-' || branch[^1] == '-' || branch.Contains("--", StringComparison.Ordinal) ||
            branch[8..].EnumerateRunes().Any(r => r.Value != '-' && (!Rune.IsLetterOrDigit(r) || Rune.IsUpper(r))))
            throw new ArgumentException("Use a branch label such as mission/example-project.");
        if (document.UserStories is not { Length: <= MaxStories })
            throw new ArgumentException("A PRD can contain up to 64 stories.");
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var story in document.UserStories)
        {
            if (story?.Id is not { Length: 6 } id || !id.StartsWith("US-", StringComparison.Ordinal) ||
                id.AsSpan(3).IndexOfAnyExceptInRange('0', '9') >= 0 || id == "US-000" || !ids.Add(id))
                throw new ArgumentException("Use distinct story IDs from US-001 to US-999.");
            PlanInput.Check(story.Title, "title", 180);
            PlanInput.Check(story.Description, "description", 4000, multiline: true);
            PlanInput.Check(story.Notes, "notes", 2000, true, true);
            if (story.Priority < 1 || story.AcceptanceCriteria is not { Length: > 0 and <= MaxCriteria })
                throw new ArgumentException("Supply a positive priority and one to 24 acceptance criteria.");
            foreach (var criterion in story.AcceptanceCriteria)
                PlanInput.Check(criterion, "criterion", 512, multiline: true);
        }
    }
}
