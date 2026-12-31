using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Acp.Tests;

public sealed class WireTests
{
    [Fact]
    public async Task ServerHandlesMalformedFramesStringRequestIdsAndNegotiationWithoutPrintingDiagnostics()
    {
        await using var test = new AgentFixture();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            invalid JSON
            {"jsonrpc":"2.0","id":"pre","method":"session/list","params":{}}
            {"jsonrpc":"2.0","id":9,"method":"initialize","params":{"protocolVersion":0}}
            {"jsonrpc":"2.0","id":"hello","method":"initialize","params":{"protocolVersion":2}}
            {"jsonrpc":"2.0","id":11,"method":"unsupported","params":{}}
            {"jsonrpc":"2.0","method":"unknown-notification","params":{}}
            {"jsonrpc":"2.0","id":13,"method":"session/new","params":{"cwd":"relative","mcpServers":[]}}
            {"jsonrpc":"2.0","id":14,"method":"session/list","params":{"cursor":"bad"}}
            {"jsonrpc":"2.0","id":15,"id":16,"method":"session/list","params":{}}
            """ + "\n"));
        using var output = new MemoryStream();
        await test.Server().RunAsync(input, output, test.Token);
        var responses = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line)).ToArray();
        Assert.Equal(8, responses.Length);
        Assert.All(responses, response => Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString()));
        Assert.Equal(-32700, Error(responses[0]));
        Assert.Equal(-32001, Error(responses[1]));
        Assert.Equal(-32602, Error(responses[2]));
        Assert.Equal("hello", responses[3].GetProperty("id").GetString());
        var init = responses[3].GetProperty("result");
        Assert.Equal(1, init.GetProperty("protocolVersion").GetInt32());
        Assert.False(init.GetProperty("agentCapabilities").GetProperty("mcpCapabilities").GetProperty("http").GetBoolean());
        Assert.Equal(-32601, Error(responses[4]));
        Assert.Equal(-32602, Error(responses[5]));
        Assert.Equal(-32602, Error(responses[6]));
        Assert.Equal(-32700, Error(responses[7]));
    }

    [Fact]
    public async Task UntrustedMcpServersAreNeverLaunchedAndRuntimeFailureDetailsNeverEscape()
    {
        await using var test = new AgentFixture();
        await using var pipes = await PipePair.ConnectAsync(test.Token);
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var server = test.Server().RunAsync(pipes.Agent, pipes.Agent, closing.Token);
        using var reader = new StreamReader(pipes.Client, leaveOpen: true);
        using var writer = new StreamWriter(pipes.Client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        await ReadAsync(reader, test.Token);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "session/new",
            @params = new { cwd = test.Root, mcpServers = new[] { new { name = "bad", command = "never-run" } } }
        }));
        Assert.Equal(-32602, Error(await ReadAsync(reader, test.Token)));
        Assert.Empty(test.Store.Chats("main"));
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 3, method = "session/new", @params = new { cwd = test.Root }
        }));
        var id = (await ReadAsync(reader, test.Token)).GetProperty("result").GetProperty("sessionId").GetString();
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 4, method = "session/prompt",
            @params = new { sessionId = id, prompt = new[] { new { type = "text", text = "fail" } } }
        }));
        var failure = await ReadAsync(reader, test.Token);
        Assert.Equal(-32603, Error(failure));
        Assert.DoesNotContain("private runtime detail", failure.GetRawText());
        await closing.CancelAsync();
        await server.WaitAsync(test.Token);
    }

    [Fact]
    public async Task DisconnectWhileWaitingForPermissionCancelsTheRunAndDoesNotTouchFiles()
    {
        await using var test = new AgentFixture();
        var link = await test.ConnectAsync();
        var id = (await link.Client.NewSessionAsync(test.Root, test.Token)).SessionId;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = link.Client.PromptAsync(id, "tool", onPermission: async (_, token) =>
        {
            asked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(); }
            return null;
        }, cancellationToken: test.Token);
        await asked.Task.WaitAsync(test.Token);
        await link.DisposeAsync();
        await cancelled.Task.WaitAsync(test.Token);
        var failure = await Record.ExceptionAsync(() => prompt);
        Assert.True(failure is IOException or OperationCanceledException);
        while (test.Store.Runs(id).Single().State is RunState.Running or RunState.WaitingForApproval)
            await Task.Delay(10, test.Token);
        Assert.Equal(RunState.Cancelled, Assert.Single(test.Store.Runs(id)).State);
        Assert.Equal(0, test.Workspace.Invocations);
    }

    [Fact]
    public async Task ClientHonorsCapabilitiesAndRejectsUnsupportedFilesystemRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var pipes = await PipePair.ConnectAsync(token);
        using var reader = new StreamReader(pipes.Agent, leaveOpen: true);
        using var writer = new StreamWriter(pipes.Agent, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var connection = AcpClient.ConnectAsync(pipes.Client, pipes.Client, token);
        var initialize = await ReadAsync(reader, token);
        Assert.Equal("initialize", initialize.GetProperty("method").GetString());
        var caps = initialize.GetProperty("params").GetProperty("clientCapabilities");
        Assert.False(caps.GetProperty("terminal").GetBoolean());
        Assert.False(caps.GetProperty("fs").GetProperty("readTextFile").GetBoolean());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"authMethods":[{"id":"local"}]}}""");
        await using var client = await connection;
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ListSessionsAsync(cancellationToken: token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.CloseSessionAsync("a", token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.AuthenticateAsync("unknown", token));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            client.PromptWithFilesAsync("a", "", [new("pic.png", "image/png", "AA==")], cancellationToken: token));
        var auth = client.AuthenticateAsync("local", token);
        Assert.Equal("authenticate", (await ReadAsync(reader, token)).GetProperty("method").GetString());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"result":{}}""");
        await auth;
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":"read","method":"fs/read_text_file","params":{"path":"forbidden"}}""");
        Assert.Equal(-32601, Error(await ReadAsync(reader, token)));
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":42,"method":"session/request_permission","params":{"sessionId":"unrelated"}}""");
        var denied = await ReadAsync(reader, token);
        Assert.Equal("cancelled", denied.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ClientMergesToolMetadataAndReturnsOnlyAnOfferedOpaqueOption()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var pipes = await PipePair.ConnectAsync(token);
        using var reader = new StreamReader(pipes.Agent, leaveOpen: true);
        using var writer = new StreamWriter(pipes.Agent, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var connection = AcpClient.ConnectAsync(pipes.Client, pipes.Client, token);
        await ReadAsync(reader, token);
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""");
        await using var client = await connection;
        AcpPermission? received = null;
        var prompt = client.PromptAsync("s1", "test", onPermission: (request, _) =>
        {
            received = request;
            return Task.FromResult<string?>(request.Options.Single(option => option.Kind == "reject_once").OptionId);
        }, cancellationToken: token);
        Assert.Equal("session/prompt", (await ReadAsync(reader, token)).GetProperty("method").GetString());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"t","kind":"edit","title":"Write","rawInput":{"path":"notes.md"}}}}""");
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"pending"}}}""");
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":"p","method":"session/request_permission","params":{"sessionId":"s1","toolCall":{"toolCallId":"t"},"options":[{"optionId":"opaque-2","name":"No","kind":"reject_once"},{"optionId":"opaque-1","name":"Yes","kind":"allow_once"}]}}""");
        var reply = await ReadAsync(reader, token);
        Assert.Equal("p", reply.GetProperty("id").GetString());
        Assert.Equal("opaque-2", reply.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
        Assert.NotNull(received);
        Assert.Equal("Write", received.Title);
        Assert.Equal("edit", received.Kind);
        Assert.Equal("notes.md", received.RawInput!.Value.GetProperty("path").GetString());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"result":{"stopReason":"end_turn"}}""");
        Assert.Equal("end_turn", (await prompt).StopReason);
    }

    [Fact]
    public async Task HonorsTheAdvertisedModelOptionIdAndGroupedChoices()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var pipes = await PipePair.ConnectAsync(token);
        using var reader = new StreamReader(pipes.Agent, leaveOpen: true);
        using var writer = new StreamWriter(pipes.Agent, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var connection = AcpClient.ConnectAsync(pipes.Client, pipes.Client, token);
        await ReadAsync(reader, token);
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""");
        await using var client = await connection;
        var create = client.NewSessionAsync(Path.GetTempPath(), token);
        await ReadAsync(reader, token);
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"s1","configOptions":[{"type":"select","category":"model","id":"provider-model","currentValue":"a","options":[{"group":"cloud","options":[{"value":"a"},{"value":"b"}]}]}]}}""");
        var session = await create;
        Assert.Equal(["a", "b"], session.Models);
        var change = client.SetModelAsync(session.SessionId, "b", token);
        var request = await ReadAsync(reader, token);
        Assert.Equal("session/set_config_option", request.GetProperty("method").GetString());
        Assert.Equal("provider-model", request.GetProperty("params").GetProperty("configId").GetString());
        Assert.Equal("b", request.GetProperty("params").GetProperty("value").GetString());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"result":{"configOptions":[]}}""");
        await change;
    }

    [Fact]
    public async Task ParsesSplitUtf8AndCrLfFramesAndIgnoresBlankLines()
    {
        await using var test = new AgentFixture();
        const string frame = """{"jsonrpc":"2.0","id":"🐾","method":"initialize","params":{"protocolVersion":1}}""";
        using var input = new ByteAtATime(Encoding.UTF8.GetBytes("\n" + frame + "\r\n\n"));
        using var output = new MemoryStream();
        await test.Server().RunAsync(input, output, test.Token);
        var response = JsonElement.Parse(output.ToArray());
        Assert.Equal("🐾", response.GetProperty("id").GetString());
        Assert.Equal(1, response.GetProperty("result").GetProperty("protocolVersion").GetInt32());
    }

    private sealed class ByteAtATime(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..1], token);
    }

    private static int Error(JsonElement packet) => packet.GetProperty("error").GetProperty("code").GetInt32();

    private static async Task<JsonElement> ReadAsync(StreamReader reader, CancellationToken token) =>
        JsonElement.Parse(await reader.ReadLineAsync(token) ?? throw new EndOfStreamException());
}
