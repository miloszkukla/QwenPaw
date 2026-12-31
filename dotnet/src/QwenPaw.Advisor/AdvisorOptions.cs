using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Advisor;

public sealed record AdvisorIntervention(int ConsecutiveFailures = 3, int WindowSize = 10, int WindowFailures = 4,
    int CooldownSteps = 0, int MaxInterventions = 3)
{
    public AdvisorIntervention Validate()
    {
        if (ConsecutiveFailures is < 1 or > 10000 || WindowSize is < 1 or > 10000 ||
            WindowFailures is < 1 or > 10000 || CooldownSteps is < 0 or > 10000 || MaxInterventions is < 0 or > 128)
            throw new ArgumentException("Check the Advisor failure thresholds, cooldown and intervention limit.");
        return this;
    }
}

public sealed record AdvisorOptions(bool Enabled = false, bool PlanEnabled = true, bool FollowupEnabled = true,
    bool OnDemandEnabled = true, int MaxConsults = 32, int RecentMessages = 20, AdvisorIntervention? Intervention = null,
    string? AdvisorProviderId = null, string? WorkerProviderId = null, string AdvisorThinking = "off", int TimeoutSeconds = 90)
{
    public AdvisorIntervention Intervention { get; init; } = Intervention ?? new();

    public AdvisorOptions Validate()
    {
        static bool ValidId(string? id) => id == null || id.Length is > 0 and <= 128 &&
            char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

        if (MaxConsults is < 0 or > 256 || RecentMessages is < 1 or > 200 || TimeoutSeconds is < 1 or > 600 ||
            AdvisorThinking is not ("inherit" or "off" or "low" or "medium" or "high") || Intervention == null ||
            !ValidId(AdvisorProviderId) || !ValidId(WorkerProviderId))
            throw new ArgumentException("Check the Advisor model IDs, thinking level, timeout and consultation limits.");
        Intervention.Validate();
        return this;
    }

    public string ResolveAdvisor(string primaryProviderId) => AdvisorProviderId ?? primaryProviderId;
    public string ResolveWorker(string primaryProviderId, string? subagentProviderId = null, string? explicitProviderId = null) =>
        explicitProviderId ?? WorkerProviderId ?? subagentProviderId ?? primaryProviderId;
}

public enum AdvisorPurpose { Plan, Followup, Consult }
public enum AdvisorVerdict { None, Continue, Adjust, Invalid, Failed }
public enum AdvisorStage { Started, Delta, Retrying, Completed, Failed }

public sealed record AdvisorTriggerEvent(string Reason, string Severity, int StepIndex, int InterventionIndex,
    int Failures, int WindowSize);

public sealed record AdvisorSignal(AdvisorPurpose Purpose, AdvisorStage Stage, int Attempt, string? Text = null,
    AdvisorVerdict Verdict = AdvisorVerdict.None);

/// <summary>One tool-free advisor request. The host resolves the model and owns usage accounting.</summary>
public sealed record AdvisorRequest(AdvisorPurpose Purpose, string System, string Prompt, int Attempt)
{
    [JsonIgnore] public ChatMessage[] Messages => [new(Role.System, System), new(Role.User, Prompt)];
    internal Action<string>? Stream { get; init; }
    public void ReportDelta(string text) => Stream?.Invoke(text);
}

public sealed record AdvisorReply(string Text, TokenUsage? Usage = null, string? Model = null);
public delegate Task<AdvisorReply> AdvisorModel(AdvisorRequest request, CancellationToken token);

public sealed record AdvisorDecision(AdvisorPurpose Purpose, AdvisorVerdict Verdict, string Text, ChatMessage[] Messages,
    AdvisorTriggerEvent? Trigger = null, int Attempts = 1, TokenUsage? Usage = null, string? Model = null)
{
    public bool Inject => Messages.Length > 0;
}

public sealed record AdvisorExchange(DateTimeOffset CreatedAt, AdvisorPurpose Purpose, AdvisorVerdict Verdict,
    string Prompt, string Text, int Attempts, string? Model = null, TokenUsage? Usage = null, string? Question = null,
    AdvisorTriggerEvent? Trigger = null);

public sealed record AdvisorTranscript(string AgentId, string ChatId, string Plan, int ConsultsUsed,
    IReadOnlyList<AdvisorExchange> Exchanges);