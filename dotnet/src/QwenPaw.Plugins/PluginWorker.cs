using System.Runtime.InteropServices;
using System.Text.Json;

namespace QwenPaw.Plugins;

/// <summary>Entry point for a native process implementing the single-call QwenPaw tool profile.</summary>
public static class PluginWorker
{
    public static async Task<int> RunAsync(Func<PluginInvocation, CancellationToken, Task<PluginResult>> invoke,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        var pipe = new PluginPipe(Console.OpenStandardInput(), Console.OpenStandardOutput());
        Console.SetOut(TextWriter.Null);
        try
        {
            var launch = await pipe.ReadAsync(cancellationToken, launch: true).ConfigureAwait(false);
            var identity = WorkerIdentity.Read(launch);
            string source = launch.Required("code_root", 4096);
            string revision = launch.Required("source_revision", 64);
            string backend = launch.Required("entrypoint", 512);
            if (launch.Optional("mode") != "run" || launch.Field("config").ValueKind != JsonValueKind.Object ||
                PluginFiles.Digest(source, backend, token: cancellationToken) != revision)
                return 2;

            await HandshakeAsync(pipe, identity, revision, cancellationToken).ConfigureAwait(false);
            var request = await pipe.ReadAsync(cancellationToken).ConfigureAwait(false);
            var args = PluginPipe.Request(request);
            args.Exact("name", "arguments", "workspace_id", "session_id", "tool_call_id");
            if (args.Field("arguments").ValueKind != JsonValueKind.Object)
                return 2;
            var invocation = new PluginInvocation(identity.PluginId, identity.InstanceId, identity.Generation,
                args.Required("name"), request.Required("method", 128), args.Field("arguments"), launch.Field("config"),
                args.Required("workspace_id"), args.Required("session_id", 1024), args.Required("tool_call_id", 512));

            using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var next = pipe.ReadAsync(cancellationToken);
            var task = invoke(invocation, running.Token);
            if (await Task.WhenAny(next, task).ConfigureAwait(false) == next)
            {
                running.Cancel();
                var notice = await next.ConfigureAwait(false);
                notice.Exact("jsonrpc", "method", "params");
                if (notice.Optional("method") != "request.cancel" ||
                    !JsonElement.DeepEquals(notice.Field("params").Field("request_id"), request.Field("id")))
                    return 2;
                return 0;
            }

            var result = await task.ConfigureAwait(false);
            await pipe.ReplyAsync(request.Field("id"), new
            {
                content = new[] { new { type = "text", text = result.Text } },
                is_error = result.IsError,
                metadata = new { }
            }, cancellationToken).ConfigureAwait(false);

            var stop = await next.ConfigureAwait(false);
            var stopping = PluginPipe.Request(stop, "execution.stop");
            stopping.Exact("plugin_id", "instance_id", "generation");
            identity.Match(stopping);
            await pipe.ReplyAsync(stop.Field("id"), new { stopped = true }, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) { return 3; }
        catch (Exception)
        {
            // Neither callback exceptions nor launch configuration belong on stdout or stderr.
            return 1;
        }
    }

    private static async Task HandshakeAsync(PluginPipe pipe, WorkerIdentity id, string revision, CancellationToken token)
    {
        async Task Announce(string requestId, string method, object parameters)
        {
            await pipe.RequestAsync(requestId, method, parameters, token).ConfigureAwait(false);
            var response = PluginPipe.Response(await pipe.ReadAsync(token).ConfigureAwait(false), requestId);
            response.Exact("accepted");
            if (response.Field("accepted").ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Worker admission declined.");
        }

        string runtime = $".NET {Environment.Version.Major}";
        string platform = RuntimeInformation.RuntimeIdentifier;
        var markers = new { implementation_name = "dotnet", implementation_version = Environment.Version.ToString() };
        await Announce("deps", "execution.dependencies", new
        {
            identity = id,
            snapshot = new
            {
                executable = Environment.ProcessPath,
                prefix = AppContext.BaseDirectory,
                sites = Array.Empty<string>(),
                marker_environment = markers,
                supported_tags = new[] { platform },
                distributions = new { }
            }
        }).ConfigureAwait(false);
        await Announce("hello", "execution.hello", new
        {
            id.PluginId, id.InstanceId, id.Generation,
            protocol_version = 1,
            source_revision = revision,
            python_abi = runtime,
            platform_tag = platform,
            marker_environment = markers,
            dependencies = Array.Empty<object>()
        }).ConfigureAwait(false);
        await pipe.NotifyAsync("execution.state", new
        {
            id.PluginId, id.InstanceId, id.Generation, component_state = "starting"
        }, token).ConfigureAwait(false);
        await pipe.NotifyAsync("execution.ready", id, token).ConfigureAwait(false);
        await pipe.NotifyAsync("execution.state", new
        {
            id.PluginId, id.InstanceId, id.Generation, component_state = "ready"
        }, token).ConfigureAwait(false);
    }
}
