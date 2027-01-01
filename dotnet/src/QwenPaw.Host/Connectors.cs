using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using TextContentBlock = ModelContextProtocol.Protocol.TextContentBlock;
using QwenPaw.Core;
using QwenPaw.Mcp;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Web;

namespace QwenPaw.Host;

public sealed record Connector(string Name, string Endpoint, string[]? Arguments = null,
    string? TokenVariable = null, string[]? AllowedTools = null)
{
    public McpServer ToServer()
    {
        PawHost.ValidateId(Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(Endpoint);
        McpServer server = Path.IsPathFullyQualified(Endpoint)
            ? new StdioMcpServer(Name, Endpoint, [.. Arguments ?? []])
                { WorkingDirectory = Path.GetDirectoryName(Endpoint)! }
            : new StreamableHttpMcpServer(Name, new Uri(Endpoint, UriKind.Absolute))
                { BearerTokenEnvironmentVariable = TokenVariable };
        return server with { AllowedTools = AllowedTools?.ToImmutableArray() };
    }
}

public sealed partial class PawHost
{
    public WebOptions WebOptions(string id) =>
        JsonSerializer.Deserialize<WebOptions>(Store.Setting("web:" + id) ?? "{}") ?? new();

    public void SaveWebOptions(string id, WebOptions options) =>
        Store.SetSetting("web:" + Agent(id).Id, JsonSerializer.Serialize(options));

    private sealed record Connection(McpConnection Client, IReadOnlyList<ToolBinding> Tools);
    private readonly ConcurrentDictionary<(string Agent, string Name), Connection> _mcp = new();

    // Saving a definition never grants permission to start a process. Trust lasts for this host only.
    public IReadOnlyList<Connector> Connectors(string agentId) =>
        JsonSerializer.Deserialize<List<Connector>>(Store.Setting("mcp:" + agentId) ?? "[]") ?? [];

    public void SaveConnector(string agentId, Connector spec)
    {
        Agent(agentId);
        spec.ToServer();
        if (IsConnected(agentId, spec.Name)) throw new InvalidOperationException("Disconnect before editing.");
        Store.SetSetting("mcp:" + agentId, JsonSerializer.Serialize(
            Connectors(agentId).Where(c => c.Name != spec.Name).Append(spec)));
    }

    public async Task RemoveConnectorAsync(string agentId, string name)
    {
        await DisconnectAsync(agentId, name).ConfigureAwait(false);
        await Accounts.SignOutAsync(agentId, name, true, CancellationToken.None).ConfigureAwait(false);
        Store.SetSetting("mcp:" + agentId, JsonSerializer.Serialize(Connectors(agentId).Where(c => c.Name != name)));
    }

    public bool IsConnected(string agentId, string name) => _mcp.ContainsKey((agentId, name));

    public ConnectorReader Catalog(string agentId, string name)
    {
        Agent(agentId);
        if (!_mcp.TryGetValue((agentId, name), out var active))
            throw new InvalidOperationException("Connect this MCP server first.");
        return new(active.Client);
    }

    public async Task<IReadOnlyList<string>> ConnectAsync(string agentId, Connector trusted,
        CancellationToken token = default)
    {
        Agent(agentId);
        var server = trusted.ToServer();
        var auth = new ConnectorScope(server);
        var client = await McpConnection.ConnectAsync(server, auth, Accounts.ConnectorHandler(agentId, trusted), token)
            .ConfigureAwait(false);
        try
        {
            var tools = client.SupportsTools || !client.SupportsResources && !client.SupportsPrompts
                ? await client.DiscoverAsync(token).ConfigureAwait(false) : [];
            var bindings = new List<ToolBinding>();
            foreach (var tool in tools)
            {
                string name = $"mcp__{server.Name}__{tool.Name}";
                if (name.Length > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                    throw new InvalidDataException($"Unsupported MCP tool name {name}.");
                var definition = new ToolDefinition(name, $"From {server.Name}. {tool.Description}",
                    tool.InputSchema.GetRawText(), RequiresApproval: true);
                bindings.Add(new(definition, async (call, ct) =>
                {
                    if (!_mcp.TryGetValue((agentId, server.Name), out var active) || active.Client != client)
                        throw new InvalidOperationException("The approved connector is no longer active.");
                    using var args = JsonDocument.Parse(call.Arguments);
                    var result = await client.CallToolAsync(tool.Name, args.RootElement, ct).ConfigureAwait(false);
                    var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
                    if (text.Length == 0) text = result.StructuredContent?.GetRawText() ?? "(No text returned.)";
                    return new(Role.Tool, TextBounds.Clip(text, 1_000_000), IsError: result.IsError == true);
                }) { OffloadTimeout = server.RequestTimeout });
            }
            if (!_mcp.TryAdd((agentId, server.Name), new(client, bindings)))
                throw new InvalidOperationException("This server is already connected.");
            return bindings.Select(b => b.Definition.Name).ToArray();
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task DisconnectAsync(string agentId, string name)
    {
        if (_mcp.TryRemove((agentId, name), out var connected))
            await connected.Client.DisposeAsync().ConfigureAwait(false);
    }

    // Tool calls use the expiring approval on the binding above. Only an explicit host
    // action can read a catalog item, using the same instance returned by discovery.
    private sealed class ConnectorScope(McpServer trusted) : IMcpAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(McpTrustRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReferenceEquals(request.Server, trusted) && request.Operation switch
            {
                McpOperation.Connect or McpOperation.Discover or McpOperation.DiscoverResources or
                    McpOperation.DiscoverPrompts => true,
                McpOperation.Call => request.Tool != null && request.Arguments.HasValue,
                McpOperation.ReadResource => request.Resource != null,
                McpOperation.GetPrompt => request.Prompt != null && request.Arguments.HasValue,
                _ => false
            });
        }
    }

    private async Task<IReadOnlyList<ToolBinding>> BindToolsAsync(ChatSpec chat, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tools = _mcp.Where(pair => pair.Key.Agent == chat.AgentId).SelectMany(pair => pair.Value.Tools).ToList();
        if (ExternalAgentTool(chat) is { } acp) tools.Add(acp);
        if (chat is { Channel: "console", Source: "chat", UserId: "local" }) tools.Add(TimeZoneTool());
        tools.AddRange(PlanTools(chat));
        tools.AddRange(CloudTools(chat));
        tools.AddRange(await MediaBindingsAsync(chat, ct).ConfigureAwait(false));
        if (chat is { Channel: "console", Source: "chat" } && QwenPaw.Loops.LoopOptions.Load(Store, chat.AgentId).CreateGoal)
            tools.Add(ProposeGoal(chat));
        var web = WebOptions(chat.AgentId);
        tools.AddRange(WebTools.Create(web, (name, token) => ResolveSearchKeyAsync(chat, web, name, token))
            .Select(tool => tool with { OffloadTimeout = TimeSpan.FromSeconds(30) }));
        tools.AddRange(await Browser.BindToolsAsync(chat, ct).ConfigureAwait(false));
        if (TeamTools(chat.AgentId) && chat.Channel == "console")
            tools.AddRange(Teams.Bind(chat).Select(binding => binding with { Delegates = true }));
        tools.AddRange(await CreatorToolsAsync(chat, ct).ConfigureAwait(false));
        if (DocumentToolsEnabled(chat.AgentId))
            tools.AddRange(await Documents(chat.AgentId).BindToolsAsync(chat, ct).ConfigureAwait(false));
        tools.AddRange(AnalysisTools(chat));
        tools.AddRange(MailTools(chat));
        if (Store.Setting("scheduling-tools:" + chat.AgentId) == "1") tools.AddRange(ScheduleTools(chat));
        tools.AddRange(await Plugins.BindToolsAsync(chat, ct).ConfigureAwait(false));
        return tools;
    }
}
