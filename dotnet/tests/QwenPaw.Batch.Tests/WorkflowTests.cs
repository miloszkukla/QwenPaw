using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch.Tests;

public sealed class WorkflowTests
{
    [Fact]
    public async Task ReferencesTraverseObjectsListsAndWholeStepsWithoutLosingTypes()
    {
        var host = new BatchHost();
        string json = """
            {
              "args":{"settings":{"first":{"items":[null,false,3,{"label":"世界"}]}}},
              "actions":[
                {"tool":"source","args":{"data":"${args.settings.first}"}},
                {"tool_name":"set_var","arguments":{"expr":"saved=${steps.0.data}"}},
                {"tool_name":"sink","arguments":{
                  "original":"${steps.0}",
                  "list":["${vars.saved.items.0}","${vars.saved.items.1}","${steps.0.data.items.2}"],
                  "unicode":"hello ${vars.saved.items.3.label}",
                  "raw":"$HOME ${HOME} $steps.0.text",
                  "inline":"${steps.0.ok}/${steps.1.value.items.0}/${steps.0.data.items.2}"
                }}
              ]
            }
            """;
        var body = await host.RunJsonAsync(json);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal(3, body.GetProperty("total").GetInt32());
        Assert.Equal(3, body.GetProperty("completed").GetInt32());
        Assert.Equal(["source", "sink"], host.Calls.Select(c => c.Name));
        Assert.All(host.Calls, c => Assert.Matches("^batch_[0-9a-f]{32}$", c.Id));
        Assert.NotEqual(host.Calls[0].Id, host.Calls[1].Id);
        var sink = JsonElement.Parse(host.Calls[1].Arguments);
        Assert.True(JsonElement.DeepEquals(body.GetProperty("results")[0], sink.GetProperty("original")));
        Assert.Equal(JsonValueKind.Null, sink.GetProperty("list")[0].ValueKind);
        Assert.False(sink.GetProperty("list")[1].GetBoolean());
        Assert.Equal(3, sink.GetProperty("list")[2].GetInt32());
        Assert.Equal("hello 世界", sink.GetProperty("unicode").GetString());
        Assert.Equal("$HOME ${HOME} $steps.0.text", sink.GetProperty("raw").GetString());
        Assert.Equal("true/null/3", sink.GetProperty("inline").GetString());
    }

    [Fact]
    public async Task LoopReferencesLatestExecutionByActionIndex()
    {
        var host = new BatchHost();
        string json = """
            {"actions":[
              {"tool":"set_var","args":{"expr":"i=0"}},
              {"tool":"label","args":{"name":"again"}},
              {"tool":"echo","args":{"iteration":"${vars.i}"}},
              {"tool":"set_var","args":{"expr":"i=${steps.2.iteration}+1"}},
              {"tool":"goto","args":{"label":"again","condition":"i<3"}},
              {"tool":"done","args":{"latest":"${steps.2.iteration}","final":"${vars.i}","jumped":"${steps.4.jumped}"}}
            ]}
            """;
        var body = await host.RunJsonAsync(json);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal(6, body.GetProperty("total").GetInt32());
        Assert.Equal(14, body.GetProperty("completed").GetInt32());
        Assert.Equal([0, 1, 2, 3, 4, 1, 2, 3, 4, 1, 2, 3, 4, 5],
            body.GetProperty("results").EnumerateArray().Select(s => s.GetProperty("step").GetInt32()));
        Assert.Equal([0, 1, 2], host.Calls.Take(3).Select(c => JsonElement.Parse(c.Arguments).GetProperty("iteration").GetInt32()));
        Assert.Equal(4, host.Calls.Select(c => c.Id).Distinct().Count());
        var final = JsonElement.Parse(host.Calls.Last().Arguments);
        Assert.Equal(2, final.GetProperty("latest").GetInt32());
        Assert.Equal(3, final.GetProperty("final").GetInt32());
        Assert.False(final.GetProperty("jumped").GetBoolean());
    }

    [Fact]
    public async Task JumpSkipsUnavailableToolAndLastOnlyRetainsSummary()
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync("""
            {"last_only":true,"actions":[
              {"tool":"goto","args":{"label":"done"}},
              {"tool":"unavailable"},
              {"tool":"label","args":{"name":"done"}},
              {"tool":"report","args":{"first":"${steps.0.jumped}"}}
            ]}
            """);
        Assert.Equal("report", Assert.Single(host.Calls).Name);
        Assert.True(body.GetProperty("last_step_result").GetProperty("first").GetBoolean());
        Assert.Equal(3, body.GetProperty("completed").GetInt32());
        Assert.False(body.TryGetProperty("results", out _));
    }

    [Fact]
    public async Task InputValuesAndToolResultsCannotAddTemplatesOrOperators()
    {
        var host = new BatchHost();
        host.Dispatch = (call, _) => Task.FromResult(new ChatMessage(Role.Tool,
            call.Name == "source" ? """{"message":"${vars.secret}","operand":"1+2"}""" : call.Arguments));
        string json = """
            {"args":{"input":"${steps.2.message}"},"actions":[
              {"tool":"set_var","args":{"expr":"secret=123"}},
              {"tool":"source"},
              {"tool":"set_var","args":{"expr":"value=${steps.1.operand}"}},
              {"tool":"sink","args":{"message":"reply ${steps.1.message}","input":"${args.input}","result":"${vars.value}"}}
            ]}
            """;
        var body = await host.RunJsonAsync(json);
        Assert.True(body.GetProperty("ok").GetBoolean());
        var final = JsonElement.Parse(host.Calls.Last().Arguments);
        Assert.Equal("reply ${vars.secret}", final.GetProperty("message").GetString());
        Assert.Equal("${steps.2.message}", final.GetProperty("input").GetString());
        Assert.Equal("1+2", final.GetProperty("result").GetString());
    }

    [Fact]
    public async Task ErrorContinuationHonorsEachOverrideAndRetainsFirstFailure()
    {
        var host = new BatchHost();
        host.Dispatch = (call, _) => Task.FromResult(new ChatMessage(Role.Tool,
            call.Name == "first" ? "Error: first" : call.Name == "stop" ? "Command failed 3" : call.Arguments));
        var body = await host.RunJsonAsync("""
            {"stop_on_error":false,"last_only":true,"actions":[
              {"tool":"first"},
              {"tool":"echo","args":{"was_ok":"${steps.0.ok}"}},
              {"tool":"stop","stop_on_error":true},
              {"tool":"must_not_run"}
            ]}
            """);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal(1, body.GetProperty("completed").GetInt32());
        Assert.Equal("Error: first", body.GetProperty("error").GetString());
        Assert.Equal("Command failed 3", body.GetProperty("last_step_result").GetProperty("error").GetString());
        Assert.Equal(["first", "echo", "stop"], host.Calls.Select(c => c.Name));
        Assert.False(JsonElement.Parse(host.Calls[1].Arguments).GetProperty("was_ok").GetBoolean());
    }

    [Theory]
    [InlineData("${steps.99}")]
    [InlineData("${steps.0.data.3}")]
    [InlineData("${steps.0.data.name}")]
    [InlineData("${steps.0.data.0.missing}")]
    [InlineData("${steps.0.unknown}")]
    [InlineData("${vars.unknown}")]
    public async Task MissingReferencesCanBeHandledWithoutDispatchingBrokenStep(string reference)
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync(JsonSerializer.Serialize(new
        {
            actions = new object[]
            {
                new { tool = "first", args = new { data = new[] { 1 } } },
                new { tool = "broken", args = new { value = reference }, stop_on_error = false },
                new { tool = "handled", args = new { failed = "${steps.1.ok}" } }
            }
        }));
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal(2, body.GetProperty("completed").GetInt32());
        Assert.Equal(["first", "handled"], host.Calls.Select(c => c.Name));
        Assert.False(JsonElement.Parse(host.Calls[1].Arguments).GetProperty("failed").GetBoolean());
    }

    [Fact]
    public async Task JsonStringsForActionsAndInputsWorkWithAliases()
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync(JsonSerializer.Serialize(new
        {
            actions = """[{"tool":"echo","args":{"name":"${args.project.name}"}}]""",
            args = """{"project":{"name":"sample"}}""",
            maxstep = "2"
        }));
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal("sample", body.GetProperty("results")[0].GetProperty("name").GetString());
    }
}
