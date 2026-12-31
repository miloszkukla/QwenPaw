using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor;

public sealed partial class AdvisorRun
{
    public static ToolDefinition ConsultTool { get; } = new("consult_advisor",
        "Ask for strategic guidance at a real decision point. State what you tried and the options you are weighing. " +
        "The advisor cannot run tools or inspect files. Consultations are limited per conversation.",
        """
        {"type":"object","properties":{"question":{"type":"string","minLength":1,"maxLength":2048}},"required":["question"],"additionalProperties":false}
        """);

    private readonly AdvisorSession _session;
    private readonly AdvisorOptions _options;
    private readonly AdvisorModel _ask;
    private readonly string _system;
    private readonly string _workspace;
    private readonly AdvisorTrigger _trigger;
    private readonly CancellationToken _lifetime;
    private readonly Action<AdvisorSignal>? _observer;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private string _task = "";
    private string _recent = "";
    private bool _baselined;
    private bool _planAttempted;

    public int Interventions => _trigger.Interventions;
    public int ConsultsLeft => Math.Max(0, _options.MaxConsults - _session.ConsultsUsed);
    public bool CanConsult => _options.Enabled && _options.OnDemandEnabled && ConsultsLeft > 0 && !_lifetime.IsCancellationRequested;
    public string? PlanError { get; private set; }

    internal AdvisorRun(AdvisorSession session, AdvisorOptions options, AdvisorModel ask, string? workspace, string? guidance,
        Action<AdvisorSignal>? observer, CancellationToken lifetime)
    {
        _session = session;
        _options = options;
        _ask = ask;
        _workspace = AdvisorPrompts.Clean(workspace, 8192);
        _system = AdvisorPrompts.SystemPrompt(guidance);
        _trigger = new(options.Intervention);
        _observer = observer;
        _lifetime = lifetime;
    }

    /// <summary>Call before every worker model step, including the first. Replayed results are ignored.</summary>
    public async Task<AdvisorDecision?> BeforeStepAsync(IReadOnlyList<ChatMessage> history,
        IReadOnlyList<ToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.Enabled)
            return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        var token = linked.Token;
        await _session.Serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _session.EnsureCurrent(_lifetime);
            string latest = AdvisorPrompts.LatestTask(history);
            if (latest.Length > 0)
                _task = latest;
            var plan = _session.Plan;
            _recent = AdvisorPrompts.Recent(history, _options.RecentMessages, plan);
            var trigger = _options.FollowupEnabled ? Scan(history, token) : null;
            if (_options.PlanEnabled && !_planAttempted && plan.Length == 0 && _task.Length > 0)
            {
                _planAttempted = true;
                string prompt = AdvisorPrompts.Plan(_task, tools, _workspace);
                var decision = await AskAsync(AdvisorPurpose.Plan, prompt, null, null, token).ConfigureAwait(false);
                if (!decision.Inject)
                    PlanError = decision.Text;
                return decision;
            }
            if (trigger == null)
                return null;
            string followup = AdvisorPrompts.Followup(_task, plan, _recent, trigger, _options.Intervention.MaxInterventions);
            return await AskAsync(AdvisorPurpose.Followup, followup, trigger, null, token).ConfigureAwait(false);
        }
        finally
        {
            _session.Serial.Release();
        }
    }

    private AdvisorTriggerEvent? Scan(IReadOnlyList<ChatMessage> history, CancellationToken token)
    {
        if (_trigger.Exhausted || _seen.Count >= 8192)
            return null;
        var calls = new Dictionary<string, ToolCall>(StringComparer.Ordinal);
        AdvisorTriggerEvent? first = null;
        foreach (var message in history)
        {
            token.ThrowIfCancellationRequested();
            if (message.Role == Role.Assistant && message.ToolCalls != null)
                foreach (var call in message.ToolCalls)
                    if (!string.IsNullOrWhiteSpace(call.Id) && calls.Count < 8192)
                        calls[call.Id] = call;
            if (message.Role != Role.Tool)
                continue;
            string? id = message.ToolCallId;
            string key = string.IsNullOrWhiteSpace(id) ? "message/" + message.Id : "call/" + id;
            if (!_seen.Add(key))
                continue;
            if (_seen.Count >= 8192)
                break;
            if (!_baselined || first != null)
                continue;
            calls.TryGetValue(id ?? "", out var original);
            first = _trigger.Observe(message.ToolName ?? original?.Name, original?.Arguments, message.Text, message.IsError);
        }
        _baselined = true;
        return first;
    }

    public async Task<ChatMessage> ConsultAsync(ToolCall call, CancellationToken cancellationToken = default)
    {
        ChatMessage Reply(string text, bool error = false) => new(Role.Tool, text, ToolCallId: call.Id,
            ToolName: ConsultTool.Name, IsError: error);

        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.Enabled || !_options.OnDemandEnabled)
            return Reply("On-demand advice is disabled. " + AdvisorPrompts.Fallback);
        string? question = Question(call);
        if (question == null)
            return Reply("Provide one concrete question of up to 2048 characters.", true);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        var token = linked.Token;
        await _session.Serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            int index = _session.ReserveConsult(_options.MaxConsults, _lifetime);
            if (index == 0)
                return Reply("No consultations remain in this conversation. " + AdvisorPrompts.Fallback);
            string prompt = AdvisorPrompts.Consult(_task, _session.Plan, _recent, question, index, _options.MaxConsults);
            var decision = await AskAsync(AdvisorPurpose.Consult, prompt, null, question, token).ConfigureAwait(false);
            if (decision.Verdict == AdvisorVerdict.Failed)
                return Reply(decision.Text + " " + AdvisorPrompts.Fallback);
            _trigger.ResetCounters();
            int left = ConsultsLeft;
            string noun = left == 1 ? "consultation" : "consultations";
            return Reply($"{decision.Text}\n\n({left} {noun} left)");
        }
        finally
        {
            _session.Serial.Release();
        }
    }

    private static string? Question(ToolCall call)
    {
        if (call.Name != ConsultTool.Name || call.Arguments is not { Length: > 0 and <= 16384 })
            return null;
        try
        {
            var json = JsonElement.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 3, AllowDuplicateProperties = false });
            if (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Count() != 1 ||
                !json.TryGetProperty("question", out var item) || item.ValueKind != JsonValueKind.String)
                return null;
            string question = item.GetString()!.Trim();
            return question.Length is > 0 and <= 2048 && !question.Contains('\0')
                ? AdvisorPrompts.Clean(question, 2048) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}