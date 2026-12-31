using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Plugins;

internal sealed class WorkerProtocol(PluginPipe pipe, WorkerIdentity identity)
{
    private string CallId => $"plugin-{identity.Generation}-1";

    internal async Task StartAsync(PluginInfo plugin, string directory, JsonElement config, CancellationToken token)
    {
        await pipe.WriteAsync(new
        {
            identity.PluginId, identity.InstanceId, identity.Generation,
            mode = "run",
            source_revision = plugin.Revision,
            entrypoint = plugin.Backend,
            startup_timeout = 10,
            support_root = directory,
            code_root = directory,
            requirements_path = (string?)null,
            dependency_paths = Array.Empty<string>(),
            config
        }, token, launch: true).ConfigureAwait(false);

        var request = await pipe.ReadAsync(token).ConfigureAwait(false);
        var evidence = PluginPipe.Request(request, "execution.dependencies");
        evidence.Exact("identity", "snapshot");
        var admitted = evidence.Field("identity");
        admitted.Exact("plugin_id", "instance_id", "generation");
        identity.Match(admitted);
        var snapshot = evidence.Field("snapshot");
        snapshot.Exact("executable", "prefix", "sites", "marker_environment", "supported_tags", "distributions");
        var markers = snapshot.Field("marker_environment");
        snapshot.Field("distributions").Exact();
        if (!Path.IsPathFullyQualified(snapshot.Required("executable", 4096)) ||
            !Path.IsPathFullyQualified(snapshot.Required("prefix", 4096)) ||
            snapshot.Field("sites").ValueKind != JsonValueKind.Array || snapshot.Field("sites").GetArrayLength() != 0 ||
            markers.ValueKind != JsonValueKind.Object || snapshot.Names("supported_tags").Length == 0)
            throw new InvalidDataException("Invalid worker dependency evidence.");
        await pipe.ReplyAsync(request.Field("id"), new { accepted = true }, token).ConfigureAwait(false);

        request = await pipe.ReadAsync(token).ConfigureAwait(false);
        var hello = PluginPipe.Request(request, "execution.hello");
        hello.Exact("plugin_id", "instance_id", "generation", "protocol_version", "source_revision",
            "python_abi", "platform_tag", "marker_environment", "dependencies");
        identity.Match(hello);
        if (hello.Field("protocol_version").ValueKind != JsonValueKind.Number ||
            !hello.Field("protocol_version").TryGetInt32(out int protocol) || protocol != 1 ||
            hello.Optional("source_revision") != plugin.Revision ||
            string.IsNullOrWhiteSpace(hello.Optional("python_abi")) ||
            !snapshot.Names("supported_tags").Contains(hello.Required("platform_tag")) ||
            !JsonElement.DeepEquals(markers, hello.Field("marker_environment")) ||
            hello.Field("dependencies").ValueKind != JsonValueKind.Array || hello.Field("dependencies").GetArrayLength() != 0)
            throw new InvalidDataException("The worker handshake differs from the reviewed package.");
        await pipe.ReplyAsync(request.Field("id"), new { accepted = true }, token).ConfigureAwait(false);

        for (int i = 0; i < 8; i++)
        {
            var frame = await pipe.ReadAsync(token).ConfigureAwait(false);
            if (frame.Optional("method") == "execution.ready")
            {
                frame.Exact("jsonrpc", "method", "params");
                var ready = frame.Field("params");
                ready.Exact("plugin_id", "instance_id", "generation");
                identity.Match(ready);
                return;
            }
            CheckState(frame);
        }
        throw new InvalidDataException("The worker did not report readiness.");
    }

    private void CheckState(JsonElement frame)
    {
        frame.Exact("jsonrpc", "method", "params");
        var state = frame.Field("params");
        state.Exact("plugin_id", "instance_id", "generation", "component_state");
        identity.Match(state);
        if (frame.Optional("method") != "execution.state" || state.Optional("component_state") is not ("starting" or "ready"))
            throw new InvalidDataException("The worker reported an unsupported operation or failed state.");
    }

    internal async Task<PluginResult> InvokeAsync(ChatSpec chat, string toolCallId, PluginTool tool,
        JsonElement arguments, CancellationToken token)
    {
        await pipe.RequestAsync(CallId, tool.Method, new
        {
            name = tool.Name,
            arguments,
            workspace_id = chat.AgentId,
            session_id = chat.SessionId,
            tool_call_id = toolCallId
        }, token).ConfigureAwait(false);
        for (int i = 0; i < 8; i++)
        {
            var frame = await pipe.ReadAsync(token).ConfigureAwait(false);
            if (frame.TryGetProperty("method", out _))
            {
                CheckState(frame);
                continue;
            }

            var result = PluginPipe.Response(frame, CallId);
            if (result.ValueKind == JsonValueKind.String)
                return new(result.GetString()!);
            var content = result.Field("content");
            var error = result.Field("is_error");
            if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() > 128 ||
                error.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined))
                throw new InvalidDataException("Invalid worker tool result.");
            var text = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.Optional("type") is not (null or "text") || item.Optional("text") is not string value)
                    throw new InvalidDataException("Only text tool results are supported.");
                text.Add(value);
            }
            return new(string.Join('\n', text), error.ValueKind == JsonValueKind.True);
        }
        throw new InvalidDataException("Too many worker notifications.");
    }

    internal Task CancelAsync(CancellationToken token) =>
        pipe.NotifyAsync("request.cancel", new { request_id = CallId, reason = "caller_cancelled" }, token);

    internal async Task StopAsync(CancellationToken token)
    {
        string id = $"plugin-{identity.Generation}-2";
        await pipe.RequestAsync(id, "execution.stop", identity, token).ConfigureAwait(false);
        var result = PluginPipe.Response(await pipe.ReadAsync(token).ConfigureAwait(false), id);
        result.Exact("stopped");
        if (result.Field("stopped").ValueKind != JsonValueKind.True)
            throw new InvalidDataException("The worker did not acknowledge shutdown.");
    }
}
