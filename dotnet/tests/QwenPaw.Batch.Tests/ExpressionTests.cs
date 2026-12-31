using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch.Tests;

public sealed class ExpressionTests
{
    [Theory]
    [InlineData("1+2*3", "7")]
    [InlineData("(1+2)*3", "9")]
    [InlineData("10/4", "2.5")]
    [InlineData("7%3", "1")]
    [InlineData("-7%3", "2")]
    [InlineData("7%-3", "-2")]
    [InlineData("-(4+1)*-2", "10")]
    [InlineData("+5", "5")]
    [InlineData("0.5+0.25", "0.75")]
    [InlineData("i+2", "5")]
    [InlineData("${vars.i}+1", "4")]
    [InlineData("(${vars.i}+1)*2", "8")]
    [InlineData("${steps.0.value}+1", "4")]
    [InlineData("${args.factor} * i", "15")]
    public async Task EvaluatesOnlySupportedArithmetic(string expression, string expected)
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync(Assignment(expression));
        Assert.True(body.GetProperty("ok").GetBoolean());
        var value = body.GetProperty("results")[1].GetProperty("value");
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), value.GetDecimal());
        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    [InlineData("i<4", true)]
    [InlineData("i>4", false)]
    [InlineData("i>=3", true)]
    [InlineData("i<=2", false)]
    [InlineData("${vars.i}==3", true)]
    [InlineData("${vars.i}!=3", false)]
    [InlineData("${steps.0.value} < ${args.max}", true)]
    [InlineData("${steps.0.ok}", true)]
    [InlineData("${args.value} == \"hello world\"", true)]
    public async Task BranchesOnScalarFlagsAndComparisons(string condition, bool jumped)
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync(JsonSerializer.Serialize(new
        {
            args = new { max = 4, value = "hello world" },
            actions = new object[]
            {
                new { tool = "set_var", args = new { expr = "i=3" } },
                new { tool = "goto", args = new { label = "done", condition } },
                new { tool = "fallthrough" },
                new { tool = "label", args = new { name = "done" } }
            }
        }));
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal(jumped, body.GetProperty("results")[1].GetProperty("jumped").GetBoolean());
        Assert.Equal(!jumped, host.Calls.Count > 0);
    }

    [Theory]
    [InlineData("hello world", "hello world")]
    [InlineData("\"hello\"", "hello")]
    [InlineData("true", "True")]
    [InlineData("FALSE", "False")]
    public async Task TextAndBooleanAssignment(string expression, string expected)
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync(Assignment(expression));
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal(expected, body.GetProperty("results")[1].GetProperty("value").ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("j+1")]
    [InlineData("i/0")]
    [InlineData("i%0")]
    [InlineData("2**3")]
    [InlineData("2//3")]
    [InlineData("true+1")]
    [InlineData("1+")]
    [InlineData("1<3")]
    [InlineData("1<<3")]
    [InlineData("i.x")]
    [InlineData("GetType()")]
    [InlineData("abs(1)")]
    [InlineData("new Thing()")]
    [InlineData("'x'+5")]
    [InlineData("i=2")]
    [InlineData("3; echo no")]
    [InlineData("${vars.missing}")]
    [InlineData("${args.value}+1")]
    [InlineData("79228162514264337593543950335+1")]
    [InlineData("1e1000")]
    public async Task MalformedOrUnsafeExpressionsStopBeforeNextTool(string expression)
    {
        var host = new BatchHost();
        var result = await host.RunJsonAsync(Assignment(expression, includeTool: true));
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("error").GetString()));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task ExpressionDepthLengthAndTermLimitsAreIndependent()
    {
        var host = new BatchHost();
        foreach (string expr in new[] { new string('-', 50) + "1", new string('1', 2049), string.Join('+', Enumerable.Repeat(1, 257)) })
        {
            var result = await host.RunJsonAsync(Assignment(expr, includeTool: true));
            Assert.False(result.GetProperty("ok").GetBoolean());
        }
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task ReturnedTextCannotInjectAComparisonOrChangeControlFlow()
    {
        var host = new BatchHost
        {
            Dispatch = (_, _) => Task.FromResult(new ChatMessage(Role.Tool, "1==1"))
        };
        var body = await host.RunJsonAsync("""
            {"actions":[
              {"tool":"source"},
              {"tool":"goto","args":{"label":"target","condition":"${steps.0.text}"}},
              {"tool":"sensitive"},
              {"tool":"label","args":{"name":"target"}},
              {"tool":"also_sensitive"}
            ]}
            """);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal("source", Assert.Single(host.Calls).Name);
    }

    [Fact]
    public async Task RecoverableExpressionFailuresLeaveEarlierVariableIntact()
    {
        var host = new BatchHost();
        var body = await host.RunJsonAsync("""
            {"actions":[
              {"tool":"set_var","args":{"expr":"i=7"}},
              {"tool":"set_var","args":{"expr":"i=i/0"},"stop_on_error":false},
              {"tool":"goto","args":{"label":"end","condition":"invalid"},"stop_on_error":false},
              {"tool":"echo","args":{"prior":"${vars.i}"}},
              {"tool":"label","args":{"name":"end"}}
            ]}
            """);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal(3, body.GetProperty("completed").GetInt32());
        Assert.Equal(7, JsonElement.Parse(Assert.Single(host.Calls).Arguments).GetProperty("prior").GetInt32());
    }

    private static string Assignment(string expression, bool includeTool = false)
    {
        var actions = new List<object>
        {
            new { tool = "set_var", args = new { expr = "i=3" } },
            new { tool = "set_var", args = new { expr = "x=" + expression } }
        };
        if (includeTool) actions.Add(new { tool = "must_not_run" });
        return JsonSerializer.Serialize(new { actions, args = new { factor = 5, value = "not numeric" } });
    }
}
