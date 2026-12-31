using System.Collections.Concurrent;
using System.Text.Json;

namespace QwenPaw.Acp;

public sealed partial class AcpClient
{
    private readonly ConcurrentDictionary<string, string> _modelOptions = new(StringComparer.Ordinal);

    public async Task AuthenticateAsync(string methodId, CancellationToken cancellationToken = default)
    {
        if (!Capabilities.AuthenticationMethods.Contains(methodId))
            throw new NotSupportedException("The agent did not offer this authentication method.");
        await RequestAsync("authenticate", new { methodId }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AcpSession> NewSessionAsync(string cwd, CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync("session/new", new
        {
            cwd = Wire.DirectoryPath(cwd), mcpServers = Array.Empty<object>()
        }, cancellationToken).ConfigureAwait(false);
        return Session(response.Required("sessionId"), response);
    }

    public async Task<AcpSessionPage> ListSessionsAsync(string? cwd = null, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (!Capabilities.ListSessions)
            throw new NotSupportedException("This agent cannot list sessions.");
        var args = new Dictionary<string, string>();
        if (cwd != null)
            args.Add("cwd", Wire.DirectoryPath(cwd));
        if (cursor != null)
            args.Add("cursor", cursor);
        var response = await RequestAsync("session/list", args, cancellationToken).ConfigureAwait(false);
        var sessions = response.Items("sessions").Select(s => new AcpSessionInfo(
            s.Required("sessionId"), s.Required("cwd", 8192), s.Text("title"),
            DateTimeOffset.TryParse(s.Text("updatedAt"), out var date) ? date : null)).ToArray();
        return new(sessions, response.Text("nextCursor"));
    }

    public async Task<AcpSession> LoadSessionAsync(string sessionId, string cwd,
        Action<AcpUpdate>? onUpdate = null, CancellationToken cancellationToken = default)
    {
        if (!Capabilities.LoadSession)
            throw new NotSupportedException("This agent cannot load session history.");
        using var replay = new PendingTurn(onUpdate, null, _stop.Token);
        if (!_turns.TryAdd(sessionId, replay))
            throw AcpException.Busy();
        try
        {
            var response = await RequestAsync("session/load", new
            {
                sessionId, cwd = Wire.DirectoryPath(cwd), mcpServers = Array.Empty<object>()
            }, cancellationToken).ConfigureAwait(false);
            replay.ThrowIfFailed();
            return Session(sessionId, response);
        }
        finally
        {
            _turns.TryRemove(sessionId, out _);
        }
    }

    public async Task<AcpSession> ResumeSessionAsync(string sessionId, string cwd,
        CancellationToken cancellationToken = default)
    {
        if (!Capabilities.ResumeSession)
            throw new NotSupportedException("This agent cannot resume sessions.");
        var response = await RequestAsync("session/resume", new
        {
            sessionId, cwd = Wire.DirectoryPath(cwd), mcpServers = Array.Empty<object>()
        }, cancellationToken).ConfigureAwait(false);
        return Session(sessionId, response);
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!Capabilities.CloseSession)
            throw new NotSupportedException("This agent cannot close sessions.");
        if (_turns.ContainsKey(sessionId))
            await CancelAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await RequestAsync("session/close", new { sessionId }, cancellationToken).ConfigureAwait(false);
        _modelOptions.TryRemove(sessionId, out _);
    }

    public async Task SetModelAsync(string sessionId, string modelId, CancellationToken cancellationToken = default)
    {
        if (!_modelOptions.TryGetValue(sessionId, out var optionId))
            throw new NotSupportedException("The agent did not offer model selection.");
        if (optionId == "")
        {
            await RequestAsync("session/set_model", new { sessionId, modelId }, cancellationToken).ConfigureAwait(false);
            return;
        }
        await SetConfigAsync(sessionId, optionId, modelId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetConfigAsync(string sessionId, string configId, string value,
        CancellationToken cancellationToken = default)
    {
        await RequestAsync("session/set_config_option", new { sessionId, configId, type = "id", value }, cancellationToken)
            .ConfigureAwait(false);
    }

    private AcpSession Session(string id, JsonElement response)
    {
        var option = response.Items("configOptions").FirstOrDefault(item =>
            item.Text("id") == "model" || item.Text("category") == "model");
        if (option.ValueKind == JsonValueKind.Object)
        {
            _modelOptions[id] = option.Required("id");
            return new(id, option.Text("currentValue"), option.Items("options")
                .SelectMany(item => item.Field("options").ValueKind == JsonValueKind.Array ? item.Items("options") : [item])
                .Select(item => item.Required("value")).ToArray(), response);
        }
        var models = response.Field("models");
        if (models.ValueKind == JsonValueKind.Object)
            _modelOptions[id] = "";
        return new(id, models.Text("currentModelId"),
            models.Items("availableModels").Select(item => item.Required("modelId")).ToArray(), response);
    }
}
