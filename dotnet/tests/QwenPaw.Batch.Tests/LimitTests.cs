using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch.Tests;

public sealed class LimitTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("invalid")]
    [InlineData("""{"actions":[]}""")]
    [InlineData("""{"actions":[null]}""")]
    [InlineData("""{"actions":"oops"}""")]
    [InlineData("""{"actions":[{}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"args":1}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"args":"[]"}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"actions":[]}""")]
    [InlineData("""{"actions":[{"tool":"echo","tool_name":"other"}]}""")]
    [InlineData("""{"actions":[{"tool":"echo","args":[] }]}""")]
    [InlineData("""{"actions":[{"tool":"echo","args":{},"arguments":{} }]}""")]
    [InlineData("""{"actions":[{"tool":"echo","wait":-1}]}""")]
    [InlineData("""{"actions":[{"tool":"echo","wait":61}]}""")]
    [InlineData("""{"actions":[{"tool":"echo","wait":"NaN"}]}""")]
    [InlineData("""{"actions":[{"tool":"echo","stop_on_error":"false"}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"maxstep":0}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"maxstep":501}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"maxstep":2.5}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"file_path":"plan.json"}""")]
    [InlineData("""{"actions":[{"tool":"echo"}],"extra":true}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"label","args":{"name":"x"}},{"tool":"label","args":{"name":"x"}}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"label"}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"goto","args":{"label":"unknown"}}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"goto","args":{"label":"${vars.label}"}}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"run_tool_batch"}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":" Run_Tool_Batch "}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"${args.tool}"}],"args":{"tool":"other"}}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"set_var","args":{}}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"other","args":{"q":"${args.missing}"}}]}""")]
    [InlineData("""{"actions":[{"tool":"echo"},{"tool":"other","args":{"q":"${steps.0..value}"}}]}""")]
    public async Task InvalidPlanNeverStartsARealAction(string input)
    {
        var host = new BatchHost();
        var result = await host.RunJsonAsync(input);
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("error").GetString()));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task MaximumActionCountIsIndependentOfExecutedStepLimit()
    {
        var host = new BatchHost();
        string Plan(int count) => JsonSerializer.Serialize(new { actions = Enumerable.Repeat(new { tool = "read" }, count) });
        Assert.True((await host.RunAsync(Plan(51), BatchHost.Token)).IsError);
        Assert.Empty(host.Calls);
        Assert.False((await host.RunAsync(Plan(50), BatchHost.Token)).IsError);
        Assert.Equal(50, host.Calls.Count);
    }

    [Fact]
    public async Task EveryJumpCountsAgainstTheExecutionBudget()
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync("""
            {"maxstep":7,"stop_on_error":false,"actions":[
              {"tool":"label","args":{"name":"again"}},
              {"tool":"goto","args":{"label":"again"}},
              {"tool":"unreachable"}
            ]}
            """);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal(7, body.GetProperty("completed").GetInt32());
        var results = body.GetProperty("results");
        Assert.Equal(8, results.GetArrayLength());
        Assert.Equal(1, results[7].GetProperty("step").GetInt32());
        Assert.Contains("maximum execution steps", body.GetProperty("error").GetString());
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task RecursiveCallbackCannotWrapASecondBatch()
    {
        var host = new BatchHost();
        int entered = 0;
        host.Dispatch = async (call, token) =>
        {
            if (++entered > 1) return new ChatMessage(Role.Tool, "unexpected");
            var inner = await host.RunAsync("""{"actions":[{"tool":"nested"}]}""", token);
            return inner with { ToolCallId = call.Id, ToolName = call.Name };
        };
        var body = await host.RunJsonAsync("""{"actions":[{"tool":"wrapper"}]}""");
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Contains("Recursive", body.GetProperty("error").GetString());
        Assert.Single(host.Calls);
    }

    [Fact]
    public async Task LargeInputAndExpansionAreRejectedWithoutDispatch()
    {
        var host = new BatchHost();
        string value = new('你', 90000);
        var input = await host.RunAsync(JsonSerializer.Serialize(new { args = new { value }, actions = new[] { new { tool = "echo" } } }),
            BatchHost.Token);
        Assert.True(input.IsError);
        var body = await host.RunJsonAsync(JsonSerializer.Serialize(new
        {
            stop_on_error = false,
            args = new { text = new string('a', 100000) },
            actions = new object[]
            {
                new { tool = "echo", args = new { message = "${args.text}${args.text}${args.text}" } },
                new { tool = "must_not_run" }
            }
        }));
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Contains("limit", body.GetProperty("error").GetString());
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task OversizedResultStopsEvenWhenStepErrorsAreRecoverable()
    {
        var host = new BatchHost
        {
            Dispatch = (_, _) => Task.FromResult(new ChatMessage(Role.Tool, new string('a', 262145)))
        };
        var body = await host.RunJsonAsync("""{"stop_on_error":false,"actions":[{"tool":"large"},{"tool":"later"}]}""");
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Contains("256 KiB", body.GetProperty("error").GetString());
        Assert.Equal("large", Assert.Single(host.Calls).Name);
    }

    [Fact]
    public async Task CancellationInterruptsPostStepWait()
    {
        var host = new BatchHost();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(BatchHost.Token);
        var running = host.RunAsync("""{"actions":[{"tool":"first","wait":60},{"tool":"later"}]}""", stop.Token);
        Assert.Equal("first", Assert.Single(host.Calls).Name);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3), BatchHost.Token));
        Assert.Single(host.Calls);
    }

    [Fact]
    public async Task CancellationInterruptsApprovalAndSkipsTheRest()
    {
        var host = new BatchHost
        {
            Dispatch = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new(Role.Tool, "unreachable");
            }
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(BatchHost.Token);
        var running = host.RunAsync("""{"stop_on_error":false,"actions":[{"tool":"pending"},{"tool":"later"}]}""", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3), BatchHost.Token));
        Assert.Equal("pending", Assert.Single(host.Calls).Name);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.RunAsync("""{"actions":[{"tool":"another"}]}""", stop.Token));
        Assert.Single(host.Calls);
    }
}
