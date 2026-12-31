using Microsoft.AspNetCore.Routing;
using QwenPaw.Advisor;
using QwenPaw.Core;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private void Advisor(RouteGroupBuilder group)
    {
        const string mode = "/advisor-mode";
        Map(group, "GET", mode, AdvisorState);
        Map(group, "POST", mode, SaveAdvisor);
        Map(group, "GET", mode + "/session", call =>
            Session(Chat(call, call.Query("chat_id") ?? throw new Rejected(400, "Provide chat_id."))));
        Map(group, "POST", mode + "/session/start", call =>
        {
            call.Body.Only("chat_id", "confirm");
            var chat = Chat(call, call.Body.Need("chat_id"));
            call.Confirm();
            if (!_host.Advice(call.AgentId).Enabled) throw new Rejected(409, "Enable Advisor first.");
            _host.AdvisorCommand(chat, "on");
            return Session(chat);
        });
        Map(group, "POST", mode + "/session/exit", call =>
        {
            call.Body.Only("chat_id", "confirm");
            var chat = Chat(call, call.Body.Need("chat_id"));
            call.Confirm();
            _host.AdvisorCommand(chat, "off");
            return null;
        });
    }

    private object Session(ChatSpec chat)
    {
        var active = _host.ActiveAdvisor(chat);
        return new
        {
            chat_id = chat.Id,
            agent_id = chat.AgentId,
            active = active != null,
            consults_used = active?.ConsultsUsed ?? 0
        };
    }

    private object? Model(string? providerId)
    {
        if (providerId == null) return null;
        var provider = _host.Provider(providerId);
        return new { provider_id = provider.Id, model = Display(provider.Model) };
    }

    private object AdvisorState(Call call)
    {
        var options = _host.Advice(call.AgentId);
        var primary = call.Agent.ProviderId;
        return new
        {
            call.AgentId,
            options.Enabled,
            options.PlanEnabled,
            options.FollowupEnabled,
            options.OnDemandEnabled,
            options.MaxConsults,
            options.RecentMessages,
            options.Intervention,
            options.AdvisorThinking,
            options.TimeoutSeconds,
            advisor_model = Model(options.ResolveAdvisor(primary)),
            worker_model = Model(options.ResolveWorker(primary)),
            advisor_model_override = Model(options.AdvisorProviderId),
            worker_model_override = Model(options.WorkerProviderId),
            main_model = Model(primary)
        };
    }

    private string? ProviderSelection(Payload body, string key, string? prior)
    {
        if (!body.Has(key)) return prior;
        if (body.Object(key) is not { } slot) return null;
        slot.Only("provider_id", "model");
        var provider = _host.Provider(slot.Need("provider_id", 128));
        if (provider.Model != slot.Need("model")) throw new Rejected(400, "Select a configured provider and model pair.");
        return provider.Id;
    }

    private object SaveAdvisor(Call call)
    {
        var body = call.Body;
        body.Only("enabled", "plan_enabled", "followup_enabled", "on_demand_enabled", "max_consults", "recent_messages",
            "advisor_thinking", "timeout_seconds", "intervention", "advisor_model", "worker_model", "confirm");
        var prior = _host.Advice(call.AgentId);
        var enabled = body.Flag("enabled") ?? prior.Enabled;
        if (enabled || prior.Enabled) call.Confirm();
        if (_host.Runtime.Active.Any(run => _host.Store.GetChat(run.Snapshot.Info.ChatId)?.AgentId == call.AgentId))
            throw new Rejected(409, "Finish active runs before changing Advisor settings.");
        var intervention = body.Object("intervention") ?? Payload.Empty;
        intervention.Only("consecutive_failures", "window_size", "window_failures", "cooldown_steps", "max_interventions");
        var limits = prior.Intervention;
        var options = prior with
        {
            Enabled = enabled,
            PlanEnabled = body.Flag("plan_enabled") ?? prior.PlanEnabled,
            FollowupEnabled = body.Flag("followup_enabled") ?? prior.FollowupEnabled,
            OnDemandEnabled = body.Flag("on_demand_enabled") ?? prior.OnDemandEnabled,
            MaxConsults = body.Number("max_consults") ?? prior.MaxConsults,
            RecentMessages = body.Number("recent_messages") ?? prior.RecentMessages,
            AdvisorThinking = body.Text("advisor_thinking", 16) ?? prior.AdvisorThinking,
            TimeoutSeconds = body.Number("timeout_seconds") ?? prior.TimeoutSeconds,
            AdvisorProviderId = ProviderSelection(body, "advisor_model", prior.AdvisorProviderId),
            WorkerProviderId = ProviderSelection(body, "worker_model", prior.WorkerProviderId),
            Intervention = new AdvisorIntervention(
                intervention.Number("consecutive_failures") ?? limits.ConsecutiveFailures,
                intervention.Number("window_size") ?? limits.WindowSize,
                intervention.Number("window_failures") ?? limits.WindowFailures,
                intervention.Number("cooldown_steps") ?? limits.CooldownSteps,
                intervention.Number("max_interventions") ?? limits.MaxInterventions)
        };
        _host.SaveAdvice(call.AgentId, options);
        return AdvisorState(call);
    }
}
