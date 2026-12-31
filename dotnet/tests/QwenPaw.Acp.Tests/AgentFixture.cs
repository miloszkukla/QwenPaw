using System.IO.Pipes;
using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Acp.Tests;

internal sealed class AgentFixture : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-acp-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
    private readonly PawRuntime _runtime;
    internal CancellationToken Token => _deadline.Token;
    internal string Root => _root.FullName;
    internal PawStore Store { get; }
    internal EchoLoop Loop { get; } = new();
    internal TestWorkspace Workspace { get; } = new();

    internal AgentFixture()
    {
        Store = new(Root);
        Store.SaveProvider(new("fixture", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "first"));
        Store.SaveProvider(new("alt", "Alternate", ProviderKind.OpenAI, "https://example.invalid", "second"));
        Store.SaveAgent(new("main", "Main", "Welcome", "fixture"));
        Store.SaveAgent(new("other", "Other", "Welcome", "fixture"));
        _runtime = new(Root, Store, Loop, _ => Workspace);
    }

    internal AcpServer Server(string agentId = "main") => new(_runtime, Store, agentId, Root);

    internal async Task<Connection> ConnectAsync(string agentId = "main")
    {
        var pipes = await PipePair.ConnectAsync(Token);
        var serve = Server(agentId).RunAsync(pipes.Agent, pipes.Agent, Token);
        var client = await AcpClient.ConnectAsync(pipes.Client, pipes.Client, Token);
        return new(pipes, serve, client);
    }

    internal sealed class Connection(PipePair pipes, Task serve, AcpClient client) : IAsyncDisposable
    {
        internal AcpClient Client => client;
        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await pipes.Client.DisposeAsync();
            try { await serve.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { await pipes.DisposeAsync(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _deadline.CancelAsync();
        await _runtime.DisposeAsync();
        Store.Dispose();
        _deadline.Dispose();
        _root.Delete(true);
    }

    internal sealed class TestWorkspace : IWorkspace
    {
        public string Root => ".";
        public int Invocations { get; private set; }
        public IReadOnlyList<ToolDefinition> Tools => [new("write_file", "Write", "{}", true)];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) => Task.FromResult("Context");

        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations++;
            return Task.FromResult(new ChatMessage(Role.Tool, "Done"));
        }
    }

    internal sealed class EchoLoop : IAgentLoop
    {
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TurnRequest? Last { get; private set; }
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Last = request;
            var history = request.RefreshContext == null ? request.History :
                await request.RefreshContext(false, cancellationToken);
            var prompt = history.Last(m => m.Role == Role.User).Text;
            string answer;
            switch (prompt)
            {
                case "stream":
                    yield return new(TurnEventKind.Text, "Hello ");
                    await Continue.Task.WaitAsync(cancellationToken);
                    yield return new(TurnEventKind.Text, "world");
                    answer = "Hello world";
                    break;
                case "tool":
                    var call = new ToolCall(Guid.NewGuid().ToString("N"), "write_file",
                        """{"path":"output.md","content":"checked"}""");
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                    var result = await execute(call, cancellationToken);
                    yield return new(TurnEventKind.Message, Message: result);
                    answer = result.IsError ? "denied" : "approved";
                    break;
                case "wait":
                    yield return new(TurnEventKind.Text, "working");
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    yield break;
                case "fail":
                    throw new InvalidOperationException("private runtime detail");
                default:
                    answer = "echo " + prompt;
                    break;
            }
            yield return new(TurnEventKind.Usage, Usage: new(12, 4, 3));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, answer));
        }
    }
}

internal sealed record PipePair(NamedPipeServerStream Agent, NamedPipeClientStream Client) : IAsyncDisposable
{
    internal static async Task<PipePair> ConnectAsync(CancellationToken token)
    {
        var name = "qwenpaw-test-" + Guid.NewGuid().ToString("N");
        var agent = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(agent.WaitForConnectionAsync(token), client.ConnectAsync(token));
        return new(agent, client);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await Agent.DisposeAsync();
    }
}
