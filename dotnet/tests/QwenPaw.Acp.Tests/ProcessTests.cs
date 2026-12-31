using System.Diagnostics;

namespace QwenPaw.Acp.Tests;

public sealed class ProcessTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-acp-executable-");

    [Fact]
    public async Task RequiresExplicitExecutableAndDirectoryAndRejectsCredentialValues()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => AcpClient.StartAsync(new("unqualified", _root.FullName)));
        await Assert.ThrowsAsync<ArgumentException>(() => AcpClient.StartAsync(new(Environment.ProcessPath!, ".")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AcpClient.StartAsync(new(Environment.ProcessPath!, _root.FullName, EnvironmentVariables: ["KEY=private"])));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AcpClient.StartAsync(new(Environment.ProcessPath!, _root.FullName), new CancellationToken(true)));
    }

    [Fact]
    public async Task ExternalAgentReceivesOnlySelectedEnvironmentAndSeparateArguments()
    {
        if (OperatingSystem.IsWindows())
            return;
        var included = "ACP_FIXTURE_" + Guid.NewGuid().ToString("N");
        var omitted = "ACP_FIXTURE_" + Guid.NewGuid().ToString("N");
        var script = Path.Combine(_root.FullName, "trusted fixture.sh");
        await File.WriteAllTextAsync(script, """
            set -eu
            test "$1" = 'literal argument with spaces'
            test "$2" = '; echo remains literal'
            test "$SELECTED_VAR" = 'selected'
            test -z "${OMITTED_VAR-}"
            echo "$$" > child
            echo "fixture stderr" >&2
            read -r line
            echo '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"fixture","version":"1"}}}'
            read -r line
            echo '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"fixture-session","models":{"currentModelId":"a","availableModels":[{"modelId":"a","name":"A"}]}}}'
            read -r line
            case "$line" in *session/set_model*) ;; *) exit 20;; esac
            echo '{"jsonrpc":"2.0","id":3,"result":{}}'
            read -r line
            echo '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"fixture-session","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ok"}}}}'
            echo '{"jsonrpc":"2.0","id":4,"result":{"stopReason":"end_turn"}}'
            read -r line || exit 0
            """.Replace("SELECTED_VAR", included).Replace("OMITTED_VAR", omitted));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Environment.SetEnvironmentVariable(included, "selected");
        Environment.SetEnvironmentVariable(omitted, "not for the agent");
        try
        {
            var launch = new AcpLaunch("/bin/sh", _root.FullName,
                [script, "literal argument with spaces", "; echo remains literal"], [included]);
            int pid;
            await using (var client = await AcpClient.StartAsync(launch, limit.Token))
            {
                Assert.Equal("fixture", client.Capabilities.AgentName);
                var session = await client.NewSessionAsync(_root.FullName, limit.Token);
                Assert.Equal("a", session.CurrentModelId);
                await client.SetModelAsync(session.SessionId, "a", limit.Token);
                var updates = new List<AcpUpdate>();
                var result = await client.PromptAsync(session.SessionId, "test", updates.Add, cancellationToken: limit.Token);
                Assert.Equal("end_turn", result.StopReason);
                Assert.Equal("ok", Assert.Single(updates).Text);
                pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(_root.FullName, "child"), limit.Token));
            }
            AssertExited(pid);
        }
        finally
        {
            Environment.SetEnvironmentVariable(included, null);
            Environment.SetEnvironmentVariable(omitted, null);
        }
    }

    [Fact]
    public async Task UnsupportedProtocolVersionDisposesTheAgentWithoutLeakingStderr()
    {
        if (OperatingSystem.IsWindows())
            return;
        var script = Path.Combine(_root.FullName, "incompatible.sh");
        await File.WriteAllTextAsync(script, """
            echo "$$" > child
            echo "private diagnostic" >&2
            read -r line
            echo '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":999}}'
            read -r line || exit 0
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<AcpException>(() =>
            AcpClient.StartAsync(new("/bin/sh", _root.FullName, [script]), timeout.Token));
        Assert.DoesNotContain("private diagnostic", error.ToString());
        AssertExited(int.Parse(await File.ReadAllTextAsync(Path.Combine(_root.FullName, "child"), timeout.Token)));
    }

    private static void AssertExited(int id)
    {
        try
        {
            using var child = Process.GetProcessById(id);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException) { } // Reaped by the operating system.
    }

    public void Dispose() => _root.Delete(true);
}
