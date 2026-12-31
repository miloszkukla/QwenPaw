using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Modes;
using QwenPaw.Scroll;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private sealed record WorkerEvidence(ModeVerdict Verdict, string Text, string? StoryId = null,
        string? FailureKey = null, MissionStory[]? Stories = null);

    private sealed record ModeReply(string Verdict, string Evidence, string? StoryId = null, string? FailureKey = null);

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8
    };

    private WorkerEvidence ReadEvidence(ModeSession s, ModeWorker worker, string runId)
    {
        static WorkerEvidence Invalid() => new(ModeVerdict.Blocked, "Missing or invalid worker evidence. Review the archived worker chat.");
        var messages = Store.Messages(worker.ChatId, runId, oldestFirst: true, limit: 1001).Select(r => r.Message).ToArray();
        if (messages.LastOrDefault() is not { Role: Role.Assistant, IsPartial: false } answer ||
            answer.ToolCalls?.Length > 0) return Invalid();
        string text = EvictionIndex.VisibleText(answer).Trim();
        if (text.Length is 0 or > 65536 || WorkspaceService.ContainsCredentials(text)) return Invalid();
        try
        {
            if (s is { Mode: WorkflowMode.Ralph, Phase: ModePhase.Prd })
            {
                var plan = LoopPrompts.ParsePlan(text);
                return new(ModeVerdict.Passed, "Review the proposed stories before continuing.", Stories: [.. plan.Stories]);
            }
            var report = JsonSerializer.Deserialize<ModeReply>(text, ReportJson);
            if (report == null || string.IsNullOrWhiteSpace(report.Evidence) || report.Evidence.Length > 4096 ||
                report.Evidence.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'))) return Invalid();
            var verdict = report.Verdict switch
            {
                "PASS" => ModeVerdict.Passed, "RETRY" => ModeVerdict.Retry, "BLOCKED" => ModeVerdict.Blocked,
                "FAILED" => ModeVerdict.Failed, _ => throw new InvalidDataException()
            };
            bool revisit = s is { Mode: WorkflowMode.Ralph, Phase: ModePhase.Review } && verdict == ModeVerdict.Retry;
            if (revisit ? !s.Stories.Any(story => story.Passed && story.Story.Id == report.StoryId) : report.StoryId != null)
                return Invalid();
            bool failedCheck = s is { Mode: WorkflowMode.UltraQA, Phase: ModePhase.Check } && verdict == ModeVerdict.Retry;
            if (failedCheck ? string.IsNullOrWhiteSpace(report.FailureKey) || report.FailureKey.Length > 256 ||
                report.FailureKey.Any(char.IsControl) || report.FailureKey.Trim() != report.FailureKey :
                report.FailureKey != null) return Invalid();
            if (worker.Job.Check && verdict is ModeVerdict.Passed or ModeVerdict.Retry)
            {
                var result = messages.LastOrDefault(m => m.Role == Role.Tool && m.ToolName == "execute_shell_command");
                if (result == null || !result.Text.StartsWith("Exit code ", StringComparison.Ordinal) ||
                    result.IsError != (verdict == ModeVerdict.Retry))
                    return new(ModeVerdict.Blocked, "QA requires a matching exit status from an approved shell check.");
            }
            if (verdict == ModeVerdict.Passed && messages.Any(m => m.Role == Role.Tool && m.IsError &&
                m.ToolName is "write_file" or "edit_file" or "append_file" or "create_document"))
                return new(ModeVerdict.Blocked, "An edit failed or was declined. Inspect the workspace before continuing.");
            return new(verdict, report.Evidence, report.StoryId, report.FailureKey);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            return Invalid();
        }
    }

    private static string? ActiveStory(ModeSession s) =>
        s is { Mode: WorkflowMode.Ralph, Phase: ModePhase.Story or ModePhase.Verify } ? s.StoryId : null;

    private static ModeReport Blocked(ModeSession s, string[] ids, string reason) =>
        new(s.Pending!.Id, ModeVerdict.Blocked, reason, ActiveStory(s), SettledChildIds: ids);

    private static ModeReport AssembleReport(ModeSession s, string[] ids, IReadOnlyList<WorkerEvidence> results)
    {
        if (results.Count == 0) return Blocked(s, ids, "This phase has no settled result.");
        var decisive = results.OrderByDescending(r => r.Verdict).FirstOrDefault(r => r.Verdict != ModeVerdict.Passed)
            ?? results[^1];
        // Keep the decisive result in full. Additional independent evidence stays in the archived chats.
        string rest = s.Phase is ModePhase.Exec or ModePhase.Execution or ModePhase.Working
            ? "" : string.Join("\n", results.Where(r => !ReferenceEquals(r, decisive)).Select(r => r.Text));
        string evidence = decisive.Text + (rest.Length == 0 ? "" : "\n\nOther reports\n" + TextBounds.Clip(rest, 3600));
        return new(s.Pending!.Id, decisive.Verdict, evidence, ActiveStory(s) ?? decisive.StoryId, decisive.Stories,
            decisive.FailureKey, ids);
    }

    private bool WorkersSettled(ModeSession s, ModeAttempt attempt)
    {
        for (int i = 0; i < attempt.ChildIds.Length; i++)
        {
            string id = attempt.ChildIds[i];
            if (Store.GetChat(id) is not { Source: "workflow", Channel: "workflow", UserId: "local" } child ||
                child.ParentChatId != s.ChatId || child.AgentId != s.AgentId || child.GroupId != s.Id ||
                child.SessionId != attempt.Id + "-" + i || Runtime.Find(id) != null ||
                Store.Runs(id).Any(r => r.State is RunState.Running or RunState.WaitingForApproval)) return false;
        }
        return true;
    }

    private Task<ModeReport> ReconcileModeAsync(ModeStep step, CancellationToken token)
    {
        var s = step.Session;
        var attempt = step.Attempt;
        token.ThrowIfCancellationRequested();
        if (!WorkersSettled(s, attempt) || attempt.ForkIds.Length > 0)
            throw new InvalidOperationException("Settle all recorded workers before reconciliation.");
        var jobs = JobsFor(s).Jobs;
        List<WorkerEvidence> results = [];
        for (int i = 0; i < attempt.ChildIds.Length; i++)
        {
            var id = attempt.ChildIds[i];
            var chat = Chat(id);
            if (!chat.Archived) Store.SaveChat(chat with { Archived = true });
            if (i < jobs.Length && Store.Runs(id) is [{ State: RunState.Completed } run])
                results.Add(ReadEvidence(s, new(id, jobs[i], i + 1), run.Id));
        }
        if (attempt.ChildIds.Length != jobs.Length || results.Count != jobs.Length)
            return Task.FromResult(Blocked(s, attempt.ChildIds,
                "Work was interrupted. No actions were repeated. Inspect the workspace before authorizing a fresh attempt."));
        return Task.FromResult(AssembleReport(s, attempt.ChildIds, results));
    }

    private Task<IntegrationResult> CheckModeIntegrationAsync(IntegrationInput input, CancellationToken token)
    {
        var session = input.Session;
        bool verified = input.ForkIds.Length == 0 && session.LastAttempt is { ChildIds.Length: > 0 };
        foreach (var attempt in session.Attempts)
        {
            token.ThrowIfCancellationRequested();
            verified &= WorkersSettled(session, attempt) && attempt.ForkIds.Length == 0;
        }
        return Task.FromResult(new IntegrationResult(input.CheckId, verified,
            "The host checked worker identities and terminal runs in the shared workspace. No managed code forks were opened.", []));
    }
}
