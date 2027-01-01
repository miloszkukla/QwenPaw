using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapAgents(RouteGroupBuilder root)
    {
        root.MapGet("/agents", () => new { agents = _store.Agents().Select(AgentInfo) });
        root.MapGet("/agents/{agentId}", (HttpContext context) => AgentInfo(Agent(context)));
        root.MapPost("/agents", (JsonElement body) => SaveAgent(body, null));
        root.MapPut("/agents/{agentId}", (HttpContext context, JsonElement body) => SaveAgent(body, Agent(context)));
        root.MapDelete("/agents/{agentId}", async (HttpContext context) =>
        {
            var profile = Agent(context);
            if (string.Equals(profile.Id, "default", StringComparison.OrdinalIgnoreCase) || _store.Agents().Count == 1)
                throw new Fault(409, "Keep the default agent and at least one profile.");
            if (DeleteAgent == null) _store.DeleteAgent(profile.Id);
            else await DeleteAgent(profile.Id);
            if (_store.Setting("active-agent") == profile.Id)
                _store.SetSetting("active-agent", null);
            return new { deleted = true };
        });
        root.MapGet("/agents/{agentId}/memory/tags", (HttpContext context, int? page, int? page_size) =>
        {
            var workspace = _workspace(Agent(context).Id);
            var tags = workspace.ListMemoryTags(page ?? 1, page_size ?? 100, context.RequestAborted);
            return new { tags, page = page ?? 1, page_size = page_size ?? 100 };
        });
    }

    private object AgentInfo(AgentProfile agent) => new
    {
        agent.Id,
        agent.Name,
        agent.Instructions,
        description = agent.Instructions,
        agent.ProviderId,
        agent.ToolsEnabled,
        agent.ShellEnabled,
        agent.MaxSteps,
        agent.DisabledTools,
        agent.FallbackProviderId,
        enabled = true,
        pinned = agent.Id == "default",
        startup_status = "running",
        backend = "qwenpaw",
        active_model = Model(Provider(agent.ProviderId))
    };

    private object SaveAgent(JsonElement body, AgentProfile? current)
    {
        var id = current?.Id ?? Field(body, "id", 64) ?? Guid.NewGuid().ToString("N");
        if (id.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new Fault(400, "Invalid agent ID.");
        if (Field(body, "workspace_dir") is not null || Field(body, "backend") is not (null or "qwenpaw"))
            throw new Fault(400, "Use a native profile with its own local workspace.");
        if (Bool(body, "shell_enabled") && current?.ShellEnabled != true)
            throw new Fault(403, "Configure shell access in the desktop app.");

        var name = Field(body, "name", 128)?.Trim() ?? current?.Name;
        if (string.IsNullOrEmpty(name))
            throw new Fault(400, "Provide an agent name.");
        var providerId = Field(body, "provider_id") ?? current?.ProviderId ?? _store.Providers().FirstOrDefault()?.Id;
        if (body.TryGetProperty("active_model", out var model) && model.ValueKind != JsonValueKind.Null)
            providerId = SelectedProvider(model).Id;
        if (providerId is null)
            throw new Fault(400, "Configure a provider before creating an agent.");
        Provider(providerId);
        var maxSteps = current?.MaxSteps ?? 12;
        if (body.TryGetProperty("max_steps", out var steps) &&
            (steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt32(out maxSteps) || maxSteps is < 1 or > 100))
            throw new Fault(400, "max_steps must be between 1 and 100.");
        var agent = (current ?? new AgentProfile(id, name, "", providerId)) with
        {
            Name = name,
            Instructions = Field(body, "instructions", 100_000) ?? Field(body, "description", 100_000) ??
                current?.Instructions ?? "",
            ProviderId = providerId,
            FallbackProviderId = current?.ProviderId == providerId ? current.FallbackProviderId : null,
            ToolsEnabled = Bool(body, "tools_enabled", current?.ToolsEnabled ?? true),
            ShellEnabled = Bool(body, "shell_enabled", current?.ShellEnabled ?? false),
            MaxSteps = maxSteps
        };
        if (current is null)
            _store.CreateAgent(agent);
        else
            _store.SaveAgent(agent);
        return AgentInfo(agent);
    }

    private void MapProviders(RouteGroupBuilder root)
    {
        root.MapGet("/models", () => _store.Providers().Select(ProviderInfo));
        root.MapGet("/models/{id}/config", (string id) => ProviderInfo(Provider(id)));
        root.MapGet("/models/active", (HttpContext context) => new { active_llm = Model(Provider(Agent(context).ProviderId)) });
        root.MapPut("/models/active", (HttpContext context, JsonElement body) =>
        {
            var provider = SelectedProvider(body);
            var id = Field(body, "agent_id");
            if (Scope(context) is { } scope && id is not null && id != scope)
                throw new Fault(400, "Conflicting agent identifiers.");
            if (Field(body, "scope") is not (null or "agent") || Field(body, "model_type") is not (null or "chat"))
                throw new Fault(400, "Choose an agent's chat model.");
            var agent = id is null ? Agent(context) :
                _store.Agents().FirstOrDefault(a => a.Id == id) ?? throw new Fault(404, "Agent not found.");
            if (agent.ProviderId != provider.Id)
                _store.SaveAgent(agent with { ProviderId = provider.Id, FallbackProviderId = null });
            return new { active_llm = Model(provider) };
        });
    }

    private ProviderProfile Provider(string id) => _store.Providers().FirstOrDefault(p => p.Id == id) ??
        throw new Fault(404, "Provider not found.");

    private ProviderProfile SelectedProvider(JsonElement body)
    {
        var selected = Provider(Required(body, "provider_id"));
        if (Field(body, "model") is { } model && selected.Model != model)
            throw new Fault(400, "Choose the model configured in the selected provider profile.");
        return selected;
    }

    private static object Model(ProviderProfile provider) => new { provider_id = provider.Id, provider.Model };

    private static object ProviderInfo(ProviderProfile provider) => new
    {
        provider.Id,
        provider.Name,
        provider.Kind,
        provider.Model,
        provider.MaxTokens,
        provider.Temperature,
        provider.TopP,
        provider.TopK,
        provider.FrequencyPenalty,
        provider.PresencePenalty,
        provider.Seed,
        stop_count = provider.Stop?.Length ?? 0,
        enabled = true,
        model_count = 1,
        models = new[] { new { id = provider.Model, name = provider.Model } },
        // Never serialize the raw URL, environment variable name or credentials.
        base_url = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : ""
    };
}
