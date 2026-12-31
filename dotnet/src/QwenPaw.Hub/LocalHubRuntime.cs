using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using QwenPaw.Api;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Hub;

/// <summary>Local CLI runtime with an offline status response and no model, plugins or host account.</summary>
public static class LocalHubRuntime
{
    private const string Id = "hub-status";
    private const string Status = "Hub is online. Model inference and external tools are disabled.";
    private static readonly ProviderProfile Provider = new(Id, "Offline status only", ProviderKind.OpenAI,
        "offline://hub", Id);

    public static Task<HubRuntime> LaunchAsync(HubLaunch launch, CancellationToken cancellationToken) =>
        StartAsync(launch, null, cancellationToken);

    public static HubLauncher WithInference(Uri endpoint, string model, int? contextTokens = null, int maxTokens = 512)
    {
        var config = new LoopbackModel(endpoint, model, contextTokens, maxTokens);
        return (launch, token) => StartAsync(launch, config, token);
    }

    private static async Task<HubRuntime> StartAsync(HubLaunch launch, LoopbackModel? config,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = new PawStore(launch.ProfileRoot);
        var owner = new Lifetime(store);
        try
        {
            // Keep the profile slot stable across restarts. Never use a persisted URL for inference.
            var providers = store.Providers();
            var current = providers.FirstOrDefault();
            if (providers.Count > 1 || current != null && !Recognized(current))
                throw new HubException(409, "unexpected_profile_providers");
            string id = current?.Id ?? (config == null ? Id : "hub-local");
            var pinned = config?.Profile(id) ?? (Provider with { Id = id });
            var agents = store.Agents();
            foreach (var agent in agents)
            {
                ValidateAgentId(agent.Id);
                if (agent.ShellEnabled || agent.ProviderId != id || agent.FallbackProviderId != null)
                    throw new HubException(409, "unexpected_profile_agent");
                if (config != null && agent.ToolsEnabled)
                    throw new HubException(409, "disable_agent_tools_before_inference");
            }
            if (current != pinned) store.SaveProvider(pinned);
            if (agents.Count == 0)
                store.SaveAgent(new("default", "QwenPaw", "Answer the user directly.", id, ToolsEnabled: false));
            else if (agents.SingleOrDefault(a => a.Id == "default") is { Instructions: "Offline status only." } initial &&
                config != null)
                store.SaveAgent(initial with { Instructions = "Answer the user directly." });

            string Root(string agentId)
            {
                ValidateAgentId(agentId);
                return Path.Combine(launch.ProfileRoot, "workspaces", agentId);
            }

            WorkspaceService Files(string agentId) => config == null ? new(Root(agentId), allowShell: false)
                : throw new HubException(403, "hub_workspace_disabled");
            IAgentLoop loop;
            if (config == null)
                loop = new OfflineStatus(launch.Stopping);
            else
            {
                owner.Inference = new LoopbackInference(config);
                loop = launch.Wrap(owner.Inference, config.Policy(pinned));
            }
            owner.Runtime = new PawRuntime(launch.ProfileRoot, store, loop, agent => new NoTools(Root(agent.Id)));
            owner.Api = PawApi.Build(store, owner.Runtime, Files, launch.ApiToken, port: 0);
            if (config != null)
                owner.Api.Use(async (context, next) =>
                {
                    if (Allowed(context.Request.Method, context.Request.Path.Value!))
                        await next(context);
                    else
                        context.Response.StatusCode = 403;
                });
            await owner.Api.StartAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new HubRuntime(new Uri(owner.Api.Urls.Single()), owner);
        }
        catch
        {
            await owner.DisposeAsync();
            throw;
        }
    }

    private static bool Recognized(ProviderProfile profile) =>
        profile.Id is Id or "hub-local" && (profile == (Provider with { Id = profile.Id }) ||
            profile is { Kind: ProviderKind.OpenAI, BaseUrl: "hub://loopback", Name: "Local inference",
                KeyVariable: null, Temperature: null, ReasoningEffort: null, ServiceTier: null });

    private static bool Allowed(string method, string path)
    {
        var parts = path.TrimEnd('/').Split('/');
        if (parts.Length < 3 || parts[0] != "" || parts[1] != "api") return false;
        int i = parts[2] == "agents" && parts.Length > 4 ? 4 : 2;
        if (method == "GET" && parts[i] is "health" or "healthz" or "models" or "agents" or "token-usage")
            return true;
        if (parts[i] == "chats")
            return !parts.Contains("compact", StringComparer.OrdinalIgnoreCase);
        if (parts[i] == "runs") return true;
        return parts[i] == "console" && parts.Length > i + 1 && parts[i + 1] == "chat";
    }

    private static void ValidateAgentId(string id)
    {
        if (id is not { Length: >= 1 and <= 64 } || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new HubException(409, "invalid_profile_agent");
    }

    private sealed class NoTools(string root) : IWorkspace
    {
        public string Root => root;
        public IReadOnlyList<ToolDefinition> Tools => [];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult("");
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default) =>
            throw new HubException(403, "hub_tools_disabled");
    }

    private sealed class OfflineStatus(CancellationToken stopping) : IAgentLoop
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([Id]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            stopping.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(TurnEventKind.Text, Text: Status);
            await Task.Yield();
            stopping.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(TurnEventKind.Usage, Usage: new TokenUsage());
            yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, Status));
        }
    }

    private sealed class Lifetime(PawStore store) : IAsyncDisposable
    {
        public LoopbackInference? Inference;
        public PawRuntime? Runtime;
        public WebApplication? Api;
        private bool _closed;

        public async ValueTask DisposeAsync()
        {
            if (_closed) return;
            List<Exception> errors = [];
            if (Api != null)
            {
                try { await Api.StopAsync(); }
                catch (Exception ex) { errors.Add(ex); }
                try
                {
                    await Api.DisposeAsync();
                    Api = null;
                }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (Runtime != null)
            {
                try
                {
                    await Runtime.DisposeAsync();
                    Runtime = null;
                }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (Runtime == null && Api == null)
            {
                Inference?.Dispose();
                store.Dispose();
                _closed = true;
            }
            if (errors.Count != 0) throw new AggregateException(errors);
        }
    }
}
