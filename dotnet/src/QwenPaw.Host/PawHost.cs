using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Browser;
using QwenPaw.Checkpoints;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Local;
using QwenPaw.Loops;
using QwenPaw.Modes;
using QwenPaw.Plugins;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Teams;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed partial class PawHost : IAsyncDisposable
{
    public const string DefaultInstructions =
        "You are QwenPaw, a personal assistant. Answer clearly in the user's language. " +
        "Use tools when needed. Ask before consequential actions. Never invent results.";
    private readonly ConcurrentDictionary<string, (bool Shell, string? Policy, string? Profile, bool Heartbeat, WorkspaceService Files)> _files = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly IAgentLoop _inference;
    private readonly Lazy<JobScheduler> _scheduler;
    private Task? _scheduled;
    private bool _disposed;

    public string Root { get; }
    public PawStore Store { get; }
    public PawRuntime Runtime { get; }
    public ToolOffloads Offloads { get; }
    public InboxStore Inbox { get; }
    public BackgroundTasks Tasks { get; }
    public TeamService Teams { get; }
    public LoopService Loops { get; }
    public ModeService Workflows { get; }
    public ModelRouter Models { get; }
    public AccountAccess Accounts { get; }
    public PluginCatalog Plugins { get; }
    public BrowserService Browser { get; } = new();
    public JobScheduler Scheduler => _scheduler.Value;
    public static string DefaultRoot => Environment.GetEnvironmentVariable("QWENPAW_DOTNET_HOME") is { Length: > 0 } root
        ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QwenPaw.NET");

    public PawHost(string? root = null, IAgentLoop? loop = null, LocalModelFiles? custom = null,
        TimeProvider? suggestionClock = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot);
        Plugins = new(Path.Combine(Root, "plugins"), Path.Combine(Root, "plugin-state"));
        Store = new(Root);
        try
        {
            Accounts = new(Root, Store);
            Models = new(Root, custom, Accounts, () => LocalThreads);
            if (Store.Providers().Count == 0)
            {
                Store.SaveProvider(ModelRouter.Local);
                Store.SaveProvider(ModelRouter.Codex);
                foreach (var p in ModelRouter.Templates.Where(p => p.Id is "dashscope" or "ollama"))
                    Store.SaveProvider(p.Id == "ollama" ? p with { Model = "qwen3:4b" } : p);
            }
            if (Store.Agents().Count == 0)
                Store.SaveAgent(new("default", "QwenPaw", DefaultInstructions, Store.Providers().First().Id));
            _scheduler = new(() => new(Path.Combine(Root, "jobs.json"), ExecuteJobAsync));
            Inbox = new(Root);
            Offloads = new(Root, Inbox, Store);
            _inference = loop ?? Models;
            Runtime = new(Root, Store, _inference, agent => Memory(agent.Id), BindToolsAsync)
            {
                AfterTurn = CaptureIfDueAsync, Committed = QueueCheckpoint,
                PrepareTitle = PrepareTitle,
                Offloads = Offloads,
                PrepareShell = PrepareShellAsync,
                OpenTurnMemory = OpenTurnMemory,
                UsageTimeZone = () => TimeZone,
                QueryTokenUsage = QueryTokenUsageAsync,
                CreateDecisionClient = chat => OpenDecisionClient(chat.AgentId),
                CreateHistoryQuery = (recall, bytes) => new Data.HistoryAnalysis(recall, bytes).Bind()
            };
            Proactive = new(Store, GenerateSuggestionAsync, PublishSuggestionAsync, suggestionClock);
            Tasks = new(Inbox, Store, Runtime);
            Board = new(Store, Runtime, Tasks);
            Teams = new(Store, Runtime, Tasks, Workspace);
            Loops = new(Store);
            Workflows = new(Store);
        }
        catch
        {
            Offloads?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Inbox?.Dispose();
            Store.Dispose();
            Models?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Accounts?.Dispose();
            throw;
        }
    }

    public AgentProfile CurrentAgent => Store.Agents().FirstOrDefault(a => a.Id == Store.Setting("active-agent"))
        ?? Store.Agents().First();

    public AgentProfile Agent(string id) => Store.Agents().SingleOrDefault(a => a.Id == id)
        ?? throw new KeyNotFoundException($"Agent '{id}' was not found.");

    public ChatSpec Chat(string id) => Store.GetChat(id) ?? throw new KeyNotFoundException("Chat not found.");

    public ProviderProfile Provider(string id) => Store.Providers().SingleOrDefault(p => p.Id == id)
        ?? throw new KeyNotFoundException($"Provider '{id}' was not found.");

    public int LocalThreads => int.TryParse(Store.Setting("local-model-threads"), out int count) && count is > 0 and <= 256
        ? count : 0;

    public void SetLocalThreads(int threads)
    {
        if (threads is < 0 or > 256)
            throw new ArgumentOutOfRangeException(nameof(threads), "Choose automatic or 1–256 CPU threads.");
        Store.SetSetting("local-model-threads", threads == 0 ? null : threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void SelectAgent(string id) => Store.SetSetting("active-agent", Agent(id).Id);

    public static void ValidateId(string id)
    {
        if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,62}\z"))
            throw new ArgumentException("Use a short identifier with letters, digits, hyphens or underscores.");
    }

    public void SaveAgent(AgentProfile agent, bool create = false)
    {
        ValidateId(agent.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent.Name);
        var provider = Provider(agent.ProviderId);
        if (agent.MaxSteps is < 1 or > 100) throw new ArgumentException("Choose 1 to 100 model steps.");
        if (agent.FallbackProviderId is { } id && (id == provider.Id || Provider(id).Kind == ProviderKind.Codex ||
            provider.Kind == ProviderKind.Codex))
            throw new ArgumentException("Choose two distinct HTTP providers for fallback.");
        if (provider.ManagedLocal && agent.FallbackProviderId is { } other && Provider(other).ManagedLocal)
            throw new ArgumentException("Choose at most one managed CPU model for a fallback pair.");
        AgentImport.AgentImporter.CoordinateAgentChange(agent.Id, () =>
        {
            if (create) Store.CreateAgent(agent);
            else Store.SaveAgent(agent);
        });
        Workspace(agent.Id);
    }

    public void SaveProvider(ProviderProfile p)
    {
        ValidateId(p.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(p.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(p.Model);
        if (p.Id == ModelRouter.Local.Id && p != ModelRouter.Local)
            throw new ArgumentException("The managed runtime uses the bundled local preset.");
        if (p.RegisteredGguf || p.Id.StartsWith("gguf-", StringComparison.Ordinal) &&
            Store.Providers().FirstOrDefault(existing => existing.Id == p.Id)?.RegisteredGguf != false)
            throw new ArgumentException("Use the local GGUF library to manage gguf- providers.");
        if (p.Model.StartsWith('-') || p.Model.Any(char.IsControl) ||
            p.ContextSize is < 512 or > 32_000_000 || p.MaxTokens < 1 || p.MaxTokens >= p.ContextSize ||
            p.Temperature is < 0 or > 2 || p.Temperature is { } t && !double.IsFinite(t))
            throw new ArgumentException("Check the model name, temperature and token budgets.");
        if (p.KeyVariable != null && (ConnectorEnvironment.IsReserved(p.KeyVariable) ||
            !Regex.IsMatch(p.KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]*\z")))
            throw new ArgumentException("Use an environment variable name for the API key.");
        if (p.Kind == ProviderKind.Codex)
        {
            if (p.KeyVariable != null || p.BaseUrl != ModelRouter.Codex.BaseUrl)
                throw new ArgumentException("Codex uses the signed-in CLI.");
        }
        else if (p.Id != ModelRouter.Local.Id && (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != ""
            || uri.Scheme == "http" && !uri.IsLoopback && p.KeyVariable != null))
            throw new ArgumentException("Use a credential-free HTTPS base URL or a loopback endpoint.");
        Store.SaveProvider(Providers.ProviderGeneration.Validate(p));
    }

    public ChatSpec CreateChat(string agentId, string name = "New chat", string? providerId = null)
    {
        Agent(agentId);
        var chat = ChatSpec.Create(agentId, name) with { ProviderId = providerId };
        Store.SaveChat(chat);
        return chat;
    }

    private string WorkspacePath(string id) =>
        Path.Combine(Root, "workspaces", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))));

    public WorkspaceSecurityOptions Security(string id) => ReadSecurity(Store.Setting("security:" + Agent(id).Id));

    private static WorkspaceSecurityOptions ReadSecurity(string? value) => value == null ? new() :
        JsonSerializer.Deserialize<WorkspaceSecurityOptions>(value, Json)
            ?? throw new InvalidDataException("A workspace protection policy is required.");

    public void SaveSecurity(string id, WorkspaceSecurityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var agent = Agent(id);
        using var lease = WorkspaceLease.Acquire(Root, agent.Id, exclusive: true);
        var value = JsonSerializer.Serialize(options, Json);
        _ = new WorkspaceService(WorkspacePath(id), agent.ShellEnabled, ReadSecurity(value));
        Store.SetSetting("security:" + id, value);
    }

    public IReadOnlyList<ToolDefinition> SelectableTools(string agentId, bool interactive = true) =>
        ToolSelection.Choices(Agent(agentId), ScrollOptions.Load(Store, agentId), Workspace(agentId).Tools, interactive);

    public WorkspaceService Workspace(string id)
    {
        var agent = Agent(id);
        var policy = Store.Setting("security:" + id);
        var profile = Store.Setting("persona:" + id);
        bool heartbeat = (_scheduler.IsValueCreated || File.Exists(Path.Combine(Root, "jobs.json"))) &&
            Heartbeat(id)?.Job.Enabled == true;
        if (_files.TryGetValue(id, out var cached) && cached.Shell == agent.ShellEnabled && cached.Policy == policy &&
            cached.Profile == profile && cached.Heartbeat == heartbeat)
            return cached.Files;
        var path = WorkspacePath(id);
        var initialize = !Directory.Exists(path);
        var persona = ReadPersona(profile);
        var files = new WorkspaceService(path, agent.ShellEnabled, ReadSecurity(policy))
        {
            Persona = new(persona.Files, heartbeat, persona.Onboarding, persona.Language),
            DefaultTimeZone = () => TimeZone,
            AutomaticMemory = persona.AutomaticMemory
        };
        if (initialize) files.InitializeAgentFiles(persona.Language, persona.Onboarding);
        _files[id] = (agent.ShellEnabled, policy, profile, heartbeat, files);
        return files;
    }

    private async Task CaptureIfDueAsync(ChatSpec chat, CancellationToken token)
    {
        if (chat.Channel != "console" || chat.Source != "chat" || chat.UserId != "local" ||
            Store.Setting("memory-auto:" + chat.AgentId) != "1" || Store.MemoryConnection(chat.AgentId) != null)
            return;
        try
        {
            await Memory(chat.AgentId).CaptureIfDueAsync(chat, Store.History(chat.Id), token).ConfigureAwait(false);
            Store.SetSetting("memory-error:" + chat.AgentId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Store.SetSetting("memory-error:" + chat.AgentId, ex.Message);
        }
    }

    public WorkspaceCheckpoints Checkpoints(string id) =>
        new(Workspace(id).Root, Path.Combine(Root, "checkpoints"), id, new WriteGuard(Root, id));

    private sealed class WriteGuard(string root, string id) : IWorkspaceGuard
    {
        public ValueTask<IAsyncDisposable> QuiesceAsync(string workspace, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IAsyncDisposable>(WorkspaceLease.Acquire(root, id, exclusive: true));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stop.CancelAsync().ConfigureAwait(false);
        await DrainChannelsAsync().ConfigureAwait(false);
        try
        {
            if (_mobile != null) await _mobile.DisposeAsync().ConfigureAwait(false);
            if (_dispatch != null)
                try { await _dispatch.ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            if (_scheduled != null)
                try { await _scheduled.ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            if (_suggestions != null)
                try { await _suggestions.ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }
        finally
        {
            if (_scheduler.IsValueCreated) Scheduler.Dispose();
            await Tasks.DisposeAsync().ConfigureAwait(false);
            await Runtime.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_titleJobs.Values).ConfigureAwait(false);
            await Offloads.DisposeAsync().ConfigureAwait(false);
            await FinishCheckpointsAsync().ConfigureAwait(false);
            await Browser.DisposeAsync().ConfigureAwait(false);
            foreach (var id in _cloud.Keys) await DisconnectCloudAsync(id).ConfigureAwait(false);
            foreach (var id in _acp.Keys) await DisconnectRunnersAsync(id).ConfigureAwait(false);
            foreach (var key in _mcp.Keys)
                await DisconnectAsync(key.Agent, key.Name).ConfigureAwait(false);
            await Models.DisposeAsync().ConfigureAwait(false);
            Accounts.Dispose();
            Inbox.Dispose();
            Store.Dispose();
            _stop.Dispose();
        }
    }
}
