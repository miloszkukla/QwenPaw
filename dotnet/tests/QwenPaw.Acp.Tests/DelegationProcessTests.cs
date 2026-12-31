using System.Diagnostics;
using Xunit;
using static QwenPaw.Acp.Tests.RunnerFixture;

namespace QwenPaw.Acp.Tests;

public sealed class DelegationProcessTests
{
    [Fact]
    public async Task ConfiguredProcessReceivesOneApprovedDecisionAndExitsOnClose()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("paw-acp-child-");
        try
        {
            var script = Path.Combine(root.FullName, "trusted agent.sh");
            await File.WriteAllTextAsync(script, """
                set -eu
                test "$1" = '; echo literal argument'
                test -z "${QWENPAW_API_TOKEN-}${QWENPAW_VARIABLES_KEY-}${QWENPAW_OAUTH_KEY-}${QWENPAW_MOBILE_KEY-}"
                echo "$$" > child
                read -r line
                echo '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{}}}}}'
                read -r line
                echo '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"fixture"}}'
                read -r line
                echo '{"jsonrpc":"2.0","id":"p","method":"session/request_permission","params":{"sessionId":"fixture","toolCall":{"toolCallId":"action","title":"Fixture"},"options":[{"optionId":"deny","kind":"reject_once","name":"Reject"}]}}'
                read -r line
                case "$line" in *'"optionId":"deny"'*) ;; *) exit 20;; esac
                echo '{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}'
                read -r line
                case "$line" in *'session/close'*) ;; *) exit 21;; esac
                echo '{"jsonrpc":"2.0","id":4,"result":{}}'
                echo closed > state
                """);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var launch = new AcpLaunch("/bin/sh", root.FullName, [script, "; echo literal argument"]);
            await using var pool = new AcpDelegation("main", [new(First, launch)]);
            var binding = pool.Bind(Chat);
            var held = await Start(binding).WaitAsync(timeout.Token);
            Assert.Equal("permission_required", held.Text("status"));
            var id = int.Parse(await File.ReadAllTextAsync(Path.Combine(root.FullName, "child"), timeout.Token));
            using var process = Process.GetProcessById(id);
            var answer = new
            {
                action = "respond", runner = First, message = "deny", permission_id = held.Field("permission").Text("permission_id")
            };
            Assert.Contains("Reject", binding.Review!(Call(answer)).Message);
            Assert.Equal("completed", (await Run(binding, answer, timeout.Token)).Text("status"));
            await pool.CloseChatAsync(Chat.Id).WaitAsync(timeout.Token);
            Assert.True(process.HasExited);
            Assert.Equal("closed", (await File.ReadAllTextAsync(Path.Combine(root.FullName, "state"), timeout.Token)).Trim());
        }
        finally
        {
            root.Delete(true);
        }
    }
}