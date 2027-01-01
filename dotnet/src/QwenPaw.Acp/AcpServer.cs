using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Acp;

/// <summary>Exposes one configured agent over ACP v1. The host owns the runtime, store and streams.</summary>
public sealed class AcpServer(PawRuntime runtime, IPawStore store, string agentId, string workspace)
{
    public Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        if (!store.Agents().Any(agent => agent.Id == agentId))
            throw new ArgumentException("Choose a configured agent.", nameof(agentId));
        return new AgentConnection(runtime, store, agentId, Wire.DirectoryPath(workspace), input, output)
            .RunAsync(cancellationToken);
    }
}

internal sealed partial class AgentConnection
{
    private readonly PawRuntime _runtime;
    private readonly IPawStore _store;
    private readonly string _agentId;
    private readonly string _workspace;
    private readonly RpcPeer _peer;
    private readonly Dictionary<string, ActiveSession> _sessions = new(StringComparer.Ordinal);
    private bool _initialized;

    internal AgentConnection(PawRuntime runtime, IPawStore store, string agentId, string workspace,
        Stream input, Stream output)
    {
        _runtime = runtime;
        _store = store;
        _agentId = agentId;
        _workspace = workspace;
        _peer = new(input, output, HandleAsync);
    }

    internal Task RunAsync(CancellationToken token) => _peer.RunAsync(token);

    private async Task<object?> HandleAsync(string method, JsonElement args, bool notification, CancellationToken token)
    {
        if (notification && method != "session/cancel")
            return null;
        if (method == "initialize")
        {
            if (_initialized || args.Field("protocolVersion") is not { ValueKind: JsonValueKind.Number } number ||
                !number.TryGetInt32(out int version) || version < 1)
                throw AcpException.Invalid();
            _initialized = true;
            return new
            {
                protocolVersion = 1,
                agentInfo = new { name = "qwenpaw", title = "QwenPaw", version = "1.0" },
                agentCapabilities = new
                {
                    loadSession = true,
                    sessionCapabilities = new { list = new { }, resume = new { }, close = new { } },
                    promptCapabilities = new { image = true, audio = true, embeddedContext = true },
                    mcpCapabilities = new { http = false, sse = false }
                },
                authMethods = Array.Empty<object>()
            };
        }

        if (!_initialized)
            throw new AcpException(-32001, "Initialize this connection first.");
        switch (method)
        {
            case "session/new":
            case "session/load":
            case "session/resume":
                return await OpenAsync(method, args, token).ConfigureAwait(false);
            case "session/list":
                return List(args);
            case "session/cancel":
            case "session/close":
                var session = Bound(args);
                var run = session.Cancel(_runtime);
                if (method == "session/close")
                {
                    _sessions.Remove(session.Id);
                    if (run != null)
                        await run.Completion.WaitAsync(token).ConfigureAwait(false);
                }
                return new { };
            case "session/prompt":
                return await PromptAsync(Bound(args), args, token).ConfigureAwait(false);
            case "session/set_model":
            case "session/set_mode":
            case "session/set_config_option":
                return Configure(Bound(args), method, args);
            default:
                throw AcpException.Missing();
        }
    }

    private ActiveSession Bound(JsonElement args)
    {
        var id = args.Required("sessionId");
        return _sessions.TryGetValue(id, out var session) ? session : throw AcpException.Session();
    }

    private bool Owned(ChatSpec chat) =>
        chat.AgentId == _agentId && chat.Source == "acp" && chat.Channel == "acp" && !chat.Archived;

    private ChatSpec Chat(string id) =>
        _store.GetChat(id) is { } chat && Owned(chat) ? chat : throw AcpException.Session();

    private string Cwd(string id) => _store.Setting("acp.cwd." + id) ?? _workspace;

    private async Task<object> OpenAsync(string method, JsonElement args, CancellationToken token)
    {
        var servers = args.Field("mcpServers");
        if (servers.ValueKind != JsonValueKind.Undefined &&
            (servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() > 0))
            throw new AcpException(-32602, "Use MCP servers configured by the host.");
        var cwd = Wire.DirectoryPath(args.Required("cwd", 8192));
        ChatSpec chat;
        if (method == "session/new")
        {
            chat = ChatSpec.Create(_agentId, channel: "acp", source: "acp");
            _store.SaveChat(chat);
            // cwd is client metadata. PawRuntime still uses the host's configured workspace.
            _store.SetSetting("acp.cwd." + chat.Id, cwd);
        }
        else
        {
            chat = Chat(args.Required("sessionId"));
            if (Cwd(chat.Id) != cwd)
                throw AcpException.Session();
            if (_runtime.Find(chat.Id) != null || _sessions.TryGetValue(chat.Id, out var previous) && previous.Busy)
                throw AcpException.Busy();
        }

        var session = new ActiveSession(chat.Id, _store.Setting("acp.mode." + chat.Id) == "no_tools");
        _sessions[chat.Id] = session;
        if (method == "session/load")
        {
            session.Busy = true;
            try
            {
                var history = new TurnUpdates(_peer, chat.Id);
                foreach (var message in _store.History(chat.Id))
                    await history.MessageAsync(message, token).ConfigureAwait(false);
            }
            finally
            {
                session.Busy = false;
            }
        }
        return State(chat, session);
    }

    private object List(JsonElement args)
    {
        const int pageSize = 50;
        string? cwd = args.Text("cwd") is { } path ? Wire.DirectoryPath(path) : null;
        int offset = 0;
        if (args.Text("cursor") is { } cursor &&
            (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0))
            throw AcpException.Invalid();
        var rows = _store.Chats(_agentId).Where(Owned).OrderByDescending(chat => chat.UpdatedAt)
            .ThenBy(chat => chat.Id, StringComparer.Ordinal)
            .Where(chat => cwd == null || cwd == Cwd(chat.Id))
            .Skip(offset).Take(pageSize + 1).ToArray();
        var result = new Dictionary<string, object>
        {
            ["sessions"] = rows.Take(pageSize).Select(chat => new
            {
                sessionId = chat.Id, cwd = Cwd(chat.Id), title = chat.Name, updatedAt = chat.UpdatedAt
            }).ToArray()
        };
        if (rows.Length > pageSize)
            result.Add("nextCursor", (offset + pageSize).ToString(CultureInfo.InvariantCulture));
        return result;
    }

    private static string ModelId(ProviderProfile provider) => provider.Id + ":" + provider.Model;

    private Dictionary<string, object> State(ChatSpec chat, ActiveSession session)
    {
        var options = new List<object>
        {
            new
            {
                id = "mode", name = "Tools", category = "mode", type = "select",
                currentValue = session.NoTools ? "no_tools" : "default",
                options = new[]
                {
                    new { value = "default", name = "Configured tools with approvals" },
                    new { value = "no_tools", name = "No tools" }
                }
            }
        };
        var result = new Dictionary<string, object>
        {
            ["sessionId"] = chat.Id, ["configOptions"] = options,
            ["_meta"] = new Dictionary<string, string> { ["qwenpaw.agent"] = _agentId }
        };
        var configured = _store.Providers().Where(p => !string.IsNullOrWhiteSpace(p.Model)).ToArray();
        var providerId = chat.ProviderId ?? _store.Agents().First(agent => agent.Id == _agentId).ProviderId;
        if (configured.FirstOrDefault(p => p.Id == providerId) is { } selected)
        {
            options.Add(new
            {
                id = "model", name = "Model", category = "model", type = "select", currentValue = ModelId(selected),
                options = configured.Select(p => new { value = ModelId(p), name = p.Name + " · " + p.Model }).ToArray()
            });
            // The upstream Python client also understands the original model selector.
            result["models"] = new
            {
                currentModelId = ModelId(selected),
                availableModels = configured.Select(p => new { modelId = ModelId(p), name = p.Model }).ToArray()
            };
        }
        return result;
    }

    private object Configure(ActiveSession session, string method, JsonElement args)
    {
        if (session.Busy || _runtime.Find(session.Id) != null)
            throw AcpException.Busy();
        var chat = Chat(session.Id);
        var (key, value) = method switch
        {
            "session/set_model" => ("model", args.Required("modelId")),
            "session/set_mode" => ("mode", args.Required("modeId")),
            _ => (args.Required("configId"), args.Required("value"))
        };
        switch (key)
        {
            case "mode" when value is "default" or "no_tools":
                session.NoTools = value == "no_tools";
                _store.SetSetting("acp.mode." + chat.Id, value);
                break;
            case "model":
                var provider = _store.Providers().SingleOrDefault(p => ModelId(p) == value && !string.IsNullOrWhiteSpace(p.Model))
                    ?? throw AcpException.Invalid();
                try { chat = _runtime.SetChatProvider(chat, provider); }
                catch (InvalidOperationException) { throw AcpException.Busy(); }
                break;
            default:
                throw AcpException.Invalid();
        }
        return new { configOptions = State(chat, session)["configOptions"] };
    }
}
