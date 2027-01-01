using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using static QwenPaw.CloudAgents.Tests.CloudFixture;

namespace QwenPaw.CloudAgents.Tests;

public sealed class StreamTests
{
    private static object Status(string state, string text = "", string type = "", bool error = false,
        string taskId = "task1", string context = "context1") =>
        new
        {
            statusUpdate = new
            {
                taskId, contextId = context,
                status = new { state, message = new { parts = new[] { new { text } } } },
                metadata = new { message_type = type, is_error = error, raw_input = "never expose arguments" }
            }
        };

    private static object Artifact(string text, string id = "part1", bool append = true, bool last = false) =>
        new
        {
            artifactUpdate = new
            {
                taskId = "task1", contextId = "context1", append, lastChunk = last,
                artifact = new { artifactId = id, parts = new[] { new { text } } }
            }
        };

    private static object TaskPacket(string state = "TASK_STATE_SUBMITTED") =>
        new { task = new { id = "task1", contextId = "context1", status = new { state } } };

    private static void Stream(CloudFixture fixture, string data, int fragment = int.MaxValue) =>
        fixture.Private.Reply = (_, _) => Task.FromResult(Events(data, fragment));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(9)]
    [InlineData(8192)]
    public async Task IncrementalTaskStatusAndArtifactsProjectOnlyTheVisibleResponse(int fragment)
    {
        using var f = new CloudFixture();
        var events = new[]
        {
            TaskPacket(), Status("TASK_STATE_WORKING", "private", "thinking"),
            Status("WORKING", "input", "tool_use"), Status("WORKING", "output", "tool_result"),
            Status("WORKING", "error", "tool_result", true), Status("WORKING", "status"),
            Artifact("First"), Artifact("Replaced", append: false), Artifact(" + more"),
            Artifact("\nSecond", "part2", last: true), Status("TASK_STATE_COMPLETED", "done")
        };
        Stream(f, string.Concat(events.Select(item => Data(Rpc(item)))), fragment);
        var result = await f.Invoke();
        Assert.Equal(new CloudResult("Replaced + more\nSecond", "task1", "context1", "TASK_STATE_COMPLETED", 11), result);
        Assert.Equal(["task", "thinking", "tool_started", "tool_done", "tool_error", "status_update", "artifact_update",
            "artifact_update", "artifact_update", "artifact_update", "status_update"], f.Updates.Select(x => x.Kind));
        Assert.Equal(Enumerable.Range(1, events.Length), f.Updates.Select(x => x.EventCount));
        Assert.All(f.Updates.Take(5), item => Assert.Empty(item.Text));
        Assert.Equal("status", f.Updates[5].Text);
        Assert.Equal("First", f.Updates[6].Text);
        Assert.Equal("Replaced + more", f.Updates[8].Text);
        Assert.Equal(result.ResponseText, f.Updates.Last().Text);
        Assert.DoesNotContain("never expose arguments", JsonSerializer.Serialize(f.Updates));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task FragmentedUtf8AndBomWithMultilineSseCommentsAndHeartbeats(string newline)
    {
        using var f = new CloudFixture();
        var lines = new[]
        {
            "\uFEFF: header", ": ping", "", "retry: 2000", "id: x", "event: message", "data: {",
            """data: "message":{"parts":[{"text":"🪴分析 "},{"text":"résumé"}]}}""", "",
            """data:{"message":{"parts":[{"text":"!"}]}}""", "", "data: [DONE]", "", "data: invalid", ""
        };
        Stream(f, string.Join(newline, lines), 1);
        var result = await f.Invoke();
        Assert.Equal("🪴分析 résumé!", result.ResponseText);
        Assert.Equal(2, result.EventCount);
        Assert.Equal(["🪴分析 résumé", "🪴分析 résumé!"], f.Updates.Select(x => x.Text));
    }

    [Theory]
    [InlineData("COMPLETED")]
    [InlineData("TASK_STATE_FAILED")]
    [InlineData("TASK_STATE_CANCELED")]
    [InlineData("cancelled")]
    [InlineData("REJECTED")]
    [InlineData("input-required")]
    [InlineData("AUTH_REQUIRED")]
    public async Task StatusOnlyResultsPreserveTerminalStateAndFallbackText(string state)
    {
        using var f = new CloudFixture();
        Stream(f, Data(Status("WORKING", "step")) + Data(Status(state, "final")).TrimEnd());
        var result = await f.Invoke();
        Assert.Equal("step\nfinal", result.ResponseText);
        Assert.Equal(state, result.TaskState);
        Stream(f, Data(TaskPacket(state)));
        Assert.Equal("[" + state + "]", (await f.Invoke()).ResponseText);
    }

    [Fact]
    public async Task TaskSnapshotArtifactsAndJsonFallbackAreSupported()
    {
        using var f = new CloudFixture();
        f.Private.Reply = (_, _) => Ready(Rpc(new
        {
            task = new
            {
                id = "task1", contextId = "context1", status = new { state = "COMPLETED" },
                artifacts = new[]
                {
                    new { artifactId = "one", parts = new object[] { new { text = "one" }, new { data = new { untrusted = "ignore" } } } },
                    new { artifactId = "two", parts = new object[] { new { file = new { uri = Other } }, new { text = "two" } } }
                }
            }
        }));
        Assert.Equal(new CloudResult("onetwo", "task1", "context1", "COMPLETED", 1), await f.Invoke());
        Assert.Single(f.Public.Requests);
        Assert.Single(f.Private.Requests);
    }

    [Fact]
    public async Task CredentialEchoAcrossFragmentsCannotReachAProgressCallback()
    {
        using var f = new CloudFixture();
        for (int i = 1; i < Key.Length; i++)
        {
            f.Updates.Clear();
            Stream(f, Data(Message("safe prefix " + Key[..i])) + Data(Message(Key[i..])), 1);
            var failure = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
            Assert.DoesNotContain(Key, failure.ToString());
            Assert.Equal("safe prefix ", Assert.Single(f.Updates).Text);
        }
    }

    [Fact]
    public async Task CredentialEchoInPartsOrIdentifiersAndJsonRpcErrorsAreRedacted()
    {
        using var f = new CloudFixture();
        object[] samples =
        [
            Rpc(Message(Key)), Message("ok", Key), Status("WORKING", taskId: Key),
            new { message = new { parts = new[] { new { text = Key[..5] }, new { text = Key[5..] } } } },
            new { error = new { message = Key, code = -32000 } }
        ];
        foreach (var sample in samples)
        {
            f.Private.Reply = (_, _) => Ready(sample);
            var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
            Assert.DoesNotContain(Key, error.ToString());
            Assert.Null(error.InnerException);
        }
        Assert.Empty(f.Updates);
    }

    [Fact]
    public async Task ProgressIsCumulativeBoundedAndNeverSplitsSurrogates()
    {
        using var f = new CloudFixture();
        string text = new string('x', 4095) + "🌍" + new string('y', 5000);
        Stream(f, Data(Message(text)) + Data(Message("end")));
        var result = await f.Invoke();
        Assert.All(f.Updates, update => Assert.Equal(text[..4095], update.Text));
        Assert.Equal(text + "end", result.ResponseText);
        Assert.DoesNotContain(text, result.ToString());
        Assert.All(f.Updates, update => Assert.DoesNotContain(text[..32], update.ToString()));
    }

    [Fact]
    public async Task MalformedPayloadsTruncationAndConflictingIdentitiesFailWithoutReplay()
    {
        using var f = new CloudFixture();
        string[] samples =
        [
            "", ":ping\n\n", "data: [DONE]\n\n", Data(TaskPacket()), Data(Artifact("partial")),
            "event: error\ndata: " + Key + "\n\n", "data: [1,2]\n\n", "data: {broken}\n\n",
            "data: {\"message\":{},\"message\":{}}\n\n",
            "data: {\"deep\":" + new string('[', 30) + new string(']', 30) + "}\n\n",
            Data(new { jsonrpc = "1.0", id = 1, result = Message("unexpected") }),
            Data(new { jsonrpc = "2.0", id = 2, result = Message("unexpected") }),
            Data(new { jsonrpc = "2.0", id = "1", result = Message("unexpected") }),
            Data(new { error = new { message = Key }, result = Message("unexpected") }),
            Data(Rpc(new { error = new { message = Key }, task = new { id = "ignored" } })),
            Data(Message("partial")) + Data(Artifact("incomplete")),
            Data(new { unknown = true }), Data(Message("")), Data(Message("hello\u0000")),
            Data(new { task = new { }, message = new { } }),
            Data(Status("bad-state")), Data(Status("WORKING", taskId: "x\nbad")),
            Data(Message("bad", "contains space")), Data(Message("bad", new string('x', 513))),
            Data(TaskPacket()) + Data(Status("COMPLETED", taskId: "task2")),
            Data(TaskPacket()) + Data(Status("COMPLETED", context: "context2"))
        ];
        foreach (var raw in samples)
        {
            Stream(f, raw);
            var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
            Assert.DoesNotContain(Key, error.ToString());
            Assert.Null(error.InnerException);
        }
        Assert.Equal(samples.Length, f.Private.Requests.Count);
    }

    [Fact]
    public async Task SizeEventCountAndAggregateTextLimitsAreIndependent()
    {
        using var f = new CloudFixture();
        string[] samples =
        [
            ":" + new string('x', CloudWire.EventBytes) + "\n",
            "data:" + new string('x', 40000) + "\ndata:" + new string('x', 40000) + "\n\n",
            string.Concat(Enumerable.Repeat(Data(Message("a")), 1025)),
            Data(Message(new string('x', 40000))) + Data(Message(new string('y', 25537))),
            new string(' ', CloudWire.ReplyBytes + 1)
        ];
        foreach (var raw in samples)
        {
            Stream(f, raw);
            var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
            Assert.Contains("limit", error.Message);
        }
        f.Private.Reply = (_, _) => Ready(Message(new string('x', 65537)));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Private.Reply = (_, _) => Ready(new { message = new { parts = Enumerable.Repeat(new { text = "x" }, 129) } });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
    }

    [Fact]
    public async Task MediaTypesAreStrictAndNonStreamingProtocolCannotConsumeEventStream()
    {
        using var f = new CloudFixture(Gateway with { Streaming = false });
        Stream(f, Data(Message("bad")));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Private.Reply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(Message("bad")), Encoding.UTF8, "text/plain")
        });
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Private.Reply = (_, _) => Task.FromResult(StreamResponse(new MemoryStream(
            Encoding.UTF8.GetBytes("\uFEFF" + JsonSerializer.Serialize(Message("ok")))), "application/a2a+json"));
        Assert.Equal("ok", (await f.Invoke()).ResponseText);
    }
}