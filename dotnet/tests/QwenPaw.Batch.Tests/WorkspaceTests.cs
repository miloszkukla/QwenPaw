using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.Batch.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qp-batch-").FullName;

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FileLoadAndResolvedActionsUseTheSameGuardedHost(bool objectRoot, bool approved)
    {
        var workspace = new WorkspaceService(Path.Combine(_root, "agent"));
        string actions = """
            [
              {"tool_name":"read_file","arguments":{"file_path":"${args.source}"}},
              {"tool_name":"write_file","arguments":{"file_path":"${args.destination}","content":"copy ${steps.0.text}"}},
              {"tool_name":"read_file","arguments":{"file_path":"${args.destination}"}}
            ]
            """;
        await workspace.WriteTextAsync("workflow.json", objectRoot ? "{\"actions\":" + actions + "}" : actions,
            BatchHost.Token);
        await workspace.WriteTextAsync("source.md", "visible data", BatchHost.Token);
        var awaiting = new TaskCompletionSource<ToolCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new BatchHost
        {
            Dispatch = async (call, token) =>
            {
                if (workspace.Review(call).Blocked) return new(Role.Tool, "Blocked by policy.", IsError: true);
                if (call.Name == "write_file")
                {
                    awaiting.SetResult(call);
                    if (!await decision.Task.WaitAsync(token)) return new(Role.Tool, "Approval denied.", IsError: true);
                }
                return await workspace.ExecuteAsync(call, token);
            }
        };
        var running = host.RunAsync("""
            {"file_path":"workflow.json","args":{"source":"source.md","destination":"report.md"},"last_only":true}
            """, BatchHost.Token);
        var pending = await awaiting.Task.WaitAsync(TimeSpan.FromSeconds(5), BatchHost.Token);
        var payload = JsonElement.Parse(pending.Arguments);
        Assert.Equal("report.md", payload.GetProperty("file_path").GetString());
        Assert.Equal("copy visible data", payload.GetProperty("content").GetString());
        Assert.False(File.Exists(Path.Combine(workspace.Root, "report.md")));
        Assert.Equal(["read_file", "read_file", "write_file"], host.Calls.Select(c => c.Name));
        decision.SetResult(approved);
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5), BatchHost.Token);
        Assert.Equal(!approved, result.IsError);
        Assert.Equal(approved, File.Exists(Path.Combine(workspace.Root, "report.md")));
        var summary = JsonElement.Parse(result.Text);
        Assert.Equal(3, summary.GetProperty("total").GetInt32());
        if (approved)
        {
            Assert.Equal(4, host.Calls.Count);
            Assert.Equal("copy visible data", await workspace.ReadTextAsync("report.md", BatchHost.Token));
            Assert.Equal("copy visible data", summary.GetProperty("last_step_result").GetProperty("text").GetString());
        }
        else
        {
            Assert.Equal(3, host.Calls.Count);
            Assert.Equal("Approval denied.", summary.GetProperty("error").GetString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/tmp/workflow.json")]
    [InlineData("../workflow.json")]
    [InlineData("data/../../one.json")]
    [InlineData("data\\..\\one.json")]
    [InlineData("C:\\tmp\\workflow.json")]
    [InlineData("\\\\server\\share\\workflow.json")]
    [InlineData("https://server.invalid/workflow.json")]
    [InlineData("workflow.py")]
    [InlineData("workflow.json\n")]
    public async Task FileNamesAreBoundToRelativeJsonPaths(string file)
    {
        var host = new BatchHost();
        var result = await host.RunAsync(JsonSerializer.Serialize(new { file_path = file }), BatchHost.Token);
        Assert.True(result.IsError);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task WorkspacePolicyPreventsBatchFileSymlinkEscape()
    {
        if (OperatingSystem.IsWindows()) return;
        var workspace = new WorkspaceService(Path.Combine(_root, "agent"));
        string outside = Path.Combine(_root, "external.json");
        await File.WriteAllTextAsync(outside, """[{"tool":"sensitive"}]""", BatchHost.Token);
        File.CreateSymbolicLink(Path.Combine(workspace.Root, "escape.json"), outside);
        var host = new BatchHost { Dispatch = workspace.ExecuteAsync };
        var result = await host.RunAsync("""{"file_path":"escape.json"}""", BatchHost.Token);
        Assert.True(result.IsError);
        Assert.Equal("read_file", Assert.Single(host.Calls).Name);
        Assert.DoesNotContain("sensitive", result.Text);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"actions":"invalid"}""")]
    [InlineData("""[{"tool":"run_tool_batch"}]""")]
    [InlineData("""[{"tool":"first"},{"tool":"later","args":{"missing":"${args.required}"}}]""")]
    [InlineData("""[{"tool":"first"},{"tool":"goto","args":{"label":"unknown"}}]""")]
    public async Task InvalidFilesFailBeforeTheFirstAction(string text)
    {
        var host = new BatchHost { Dispatch = (_, _) => Task.FromResult(new ChatMessage(Role.Tool, text)) };
        var result = await host.RunAsync("""{"file_path":"plan.json","stop_on_error":false}""", BatchHost.Token);
        Assert.True(result.IsError);
        Assert.Equal("read_file", Assert.Single(host.Calls).Name);
    }

    [Fact]
    public async Task ABlockedFileReadCannotSupplyExecutableActions()
    {
        var host = new BatchHost
        {
            Dispatch = (_, _) => Task.FromResult(new ChatMessage(Role.Tool, """[{"tool":"sensitive"}]""", IsError: true))
        };
        var result = await host.RunAsync("""{"file_path":"plan.json"}""", BatchHost.Token);
        Assert.True(result.IsError);
        Assert.Equal("read_file", Assert.Single(host.Calls).Name);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
