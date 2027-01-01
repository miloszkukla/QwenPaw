using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using Xunit;

namespace QwenPaw.Acp.Tests;

internal sealed class RunnerFixture : IAsyncDisposable
{
    internal const string Name = "delegate_external_agent";
    internal const string First = "helper";
    internal const string Second = "second";
    internal const string Secret = "private-variable-not-for-chat";
    internal static readonly AcpLaunch Launch = new(Environment.ProcessPath!, Path.GetTempPath());
    internal static readonly ChatSpec Chat = ChatSpec.Create("main");
    internal readonly ConcurrentQueue<AcpLaunch> Launches = new();
    internal readonly ConcurrentQueue<string> Decisions = new();
    internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Cancelled;
    internal int Closed;

    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly ConcurrentQueue<(PipePair Pair, Task Worker)> _connections = new();
    private int _sequence;
    internal CancellationToken Token => _stop.Token;

    internal ValueTask DisconnectAsync() => _connections.Single().Pair.Agent.DisposeAsync();

    internal AcpDelegation Create(int maxSessions = 8, TimeSpan? idle = null, AcpRunner[]? runners = null,
        TimeProvider? clock = null) =>
        new("main", runners ?? [new(First, Launch), new(Second, Launch)], ConnectAsync, maxSessions, idle)
        { DeadlineClock = clock ?? TimeProvider.System };

    internal static ToolCall Call(object args) => new(Guid.NewGuid().ToString("N"), Name,
        args as string ?? JsonSerializer.Serialize(args));

    internal static async Task<JsonElement> Run(ToolBinding tool, object args, CancellationToken token = default)
    {
        var call = Call(args);
        var result = await tool.Execute(call, token);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(Name, result.ToolName);
        Assert.False(result.IsError, result.Text);
        return JsonElement.Parse(result.Text);
    }

    internal static Task<JsonElement> Start(ToolBinding tool, string message = "hello", string runner = First) =>
        Run(tool, new { action = "start", runner, message });

    internal static Task<JsonElement> Status(ToolBinding tool, string runner = First) =>
        Run(tool, new { action = "status", runner });

    internal static async Task Reject(ToolBinding tool, object args)
    {
        var call = Call(args);
        Assert.True(tool.Review!(call).Blocked);
        var result = await tool.Execute(call, default);
        Assert.True(result.IsError, result.Text);
    }

    private async Task<AcpClient> ConnectAsync(AcpLaunch launch, CancellationToken token, Action<string[]> capture)
    {
        capture((launch.EnvironmentVariables ?? []).Select(ConnectorEnvironment.Read).OfType<string>()
            .Where(s => s.Length > 0).ToArray());
        Launches.Enqueue(launch);
        var pair = await PipePair.ConnectAsync(token);
        var worker = ServeAsync(pair, Interlocked.Increment(ref _sequence));
        _connections.Enqueue((pair, worker));
        return await AcpClient.ConnectAsync(pair.Client, pair.Client, token);
    }

    private async Task ServeAsync(PipePair pair, int number)
    {
        const string sessionId = "same-session-id";
        using var reader = new StreamReader(pair.Agent, leaveOpen: true);
        int round = 0;
        long promptId = 0;
        int permission = 0;
        string message = "";

        Task Send(object packet) => pair.Agent.WriteAsync(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(packet) + "\n"), Token).AsTask();
        Task Finish(string reason = "end_turn") => Send(new { jsonrpc = "2.0", id = promptId, result = new { stopReason = reason } });
        Task Update(string text, string sessionUpdate = "agent_message_chunk") => Send(new
        {
            jsonrpc = "2.0", method = "session/update",
            @params = new { sessionId, update = new { sessionUpdate, content = new { type = "text", text } } }
        });

        Task Ask()
        {
            object allow = new { kind = "allow_once", optionId = "accept", name = "Allow for this action" };
            object reject = new { kind = "reject_once", optionId = "deny", name = "Reject once" };
            object always = new { kind = "allow_always", optionId = "trust", name = "Always allow" };
            object[] options = message switch
            {
                "persistent" => [always],
                "duplicates" => [allow, allow],
                "unknown" => [new { kind = "auto", optionId = "accept", name = "one time" }],
                _ => [allow, reject, always]
            };
            string argument = message switch
            {
                "oversize" => new string('a', 8192),
                "credential" => Secret,
                _ => $"owner-only-detail-{permission + 1} 计划.md"
            };
            return Send(new
            {
                jsonrpc = "2.0", id = "question-" + ++permission, method = "session/request_permission",
                @params = new
                {
                    sessionId,
                    toolCall = new { toolCallId = "same-request-id", title = "Write file", kind = "edit", rawInput = new { argument } },
                    options
                }
            });
        }

        try
        {
            while (await reader.ReadLineAsync(Token) is { } line)
            {
                var request = JsonElement.Parse(line);
                var id = request.Field("id");
                switch (request.Text("method"))
                {
                    case "initialize":
                        await Send(new { jsonrpc = "2.0", id, result = new { protocolVersion = 1,
                            agentCapabilities = new { sessionCapabilities = new { close = new { } } } } });
                        break;
                    case "session/new":
                        await Send(new { jsonrpc = "2.0", id, result = new { sessionId } });
                        break;
                    case "session/close":
                        Interlocked.Increment(ref Closed);
                        await Send(new { jsonrpc = "2.0", id, result = new { } });
                        return;
                    case "session/cancel":
                        Interlocked.Increment(ref Cancelled);
                        await Finish("cancelled");
                        break;
                    case "session/prompt":
                        promptId = id.GetInt64();
                        message = request.Field("params").Field("prompt")[0].Text("text")!;
                        permission = 0;
                        round++;
                        await Update("private-thought", "agent_thought_chunk");
                        if (message == "exit")
                        {
                            await pair.Agent.DisposeAsync();
                            return;
                        }
                        if (message == "fail")
                        {
                            await Send(new { jsonrpc = "2.0", id, error = new { code = -32005, message = Secret } });
                            break;
                        }
                        if (message == "wait")
                        {
                            await Update("working");
                            Blocked.TrySetResult();
                            break;
                        }
                        if (message is "ask" or "twice" or "persistent" or "oversize" or "duplicates" or "unknown" or "credential")
                        {
                            await Update("pending ");
                            await Ask();
                            break;
                        }
                        if (message == "secret")
                        {
                            await Update(Secret[..5]);
                            await Update(Secret[5..]);
                        }
                        else if (message == "large")
                            await Update(new string('x', 11999) + "🐾" + new string('y', 30000));
                        else
                            await Update($"agent-{number}/turn-{round} {message}");
                        await Finish();
                        break;
                    case null when id.ValueKind == JsonValueKind.String:
                        var outcome = request.Field("result").Field("outcome");
                        var choice = outcome.Text("optionId") ?? "cancelled";
                        Decisions.Enqueue(choice);
                        if (message == "twice" && permission == 1)
                            await Ask();
                        else
                        {
                            await Update(choice);
                            await Finish();
                        }
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException || ex is OperationCanceledException && Token.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var (pair, worker) in _connections)
        {
            await pair.DisposeAsync();
            await worker;
        }
        _stop.Dispose();
    }
}
