using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Decisions.Tests;

public sealed class ReviewTests : DecisionFixture
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReviewCanNeverRemoveAnApproval(bool required)
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), required, operation: "write", sandboxed: true);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.Equal(required, review.RequiresApproval);
        Assert.True(review.LowRisk);
        Assert.Equal("routine", review.Impact);
        Assert.Equal(.98, review.Confidence);
        Assert.Equal(new TokenUsage(40), review.Usage);
        var request = Assert.Single(model.Requests);
        Assert.Equal(["model", "questions", "state"], request.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(ModelName, request.GetProperty("model").GetString());
        var state = request.GetProperty("state");
        Assert.Equal("tool-risk-v6", state.GetProperty("schema").GetString());
        Assert.Equal("write_file", state.GetProperty("tool").GetString());
        Assert.Equal("write", state.GetProperty("operation").GetString());
        Assert.Equal("report.md", state.GetProperty("target").GetString());
        Assert.True(state.GetProperty("sandboxed").GetBoolean());
        Assert.Equal(required, state.GetProperty("baseline_ask").GetBoolean());
        Assert.Equal(["content", "file_path"], state.GetProperty("parameter_names").EnumerateArray().Select(p => p.GetString()));
        Assert.DoesNotContain("private-value", request.GetRawText());
        var questions = request.GetProperty("questions");
        Assert.Equal(4, questions.EnumerateObject().Count());
        Assert.Equal("choice", questions.GetProperty("impact").GetProperty("type").GetString());
        Assert.Equal(["read_only", "routine", "risky", "unclear"],
            questions.GetProperty("impact").GetProperty("criteria").EnumerateObject().Select(p => p.Name));
        foreach (var name in new[] { "destructive", "secret_exposure", "privilege_change" })
        {
            var question = questions.GetProperty(name);
            Assert.Equal("noul", question.GetProperty("type").GetString());
            Assert.False(question.TryGetProperty("criteria", out _));
            Assert.False(string.IsNullOrEmpty(question.GetProperty("instructions").GetString()));
        }
    }

    [Theory]
    [InlineData(false, .8, .8, .1, true)]
    [InlineData(false, .799, .8, .1, false)]
    [InlineData(false, .8, .799, .1, false)]
    [InlineData(false, .8, .8, .101, false)]
    [InlineData(true, .95, .95, .02, true)]
    [InlineData(true, .949, .95, .02, false)]
    [InlineData(true, .95, .949, .02, false)]
    [InlineData(true, .95, .95, .021, false)]
    public async Task BothConfidenceAndProbabilityMustClearTheApplicableThreshold(bool baseline, double confidence,
        double selected, double risk, bool lowRisk)
    {
        var model = new Model
        {
            Modify = response =>
            {
                var answers = response["answers"]!;
                answers["impact"]!["confidence"] = confidence;
                answers["impact"]!["probabilities"]!["routine"] = selected;
                answers["impact"]!["probabilities"]!["risky"] = .98 - selected;
                answers["destructive"]!["noul"] = risk;
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), baseline);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.Equal(lowRisk, review.LowRisk);
        Assert.Equal(baseline || !lowRisk, review.RequiresApproval);
    }

    [Theory]
    [InlineData("destructive", "data loss")]
    [InlineData("secret_exposure", "secret exposure")]
    [InlineData("privilege_change", "permission changes")]
    public async Task IndividualRiskSignalsEscalateToConfirmation(string field, string reason)
    {
        var model = new Model { Modify = response => response["answers"]![field]!["noul"] = .5 };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), false);
        Assert.True(review.RequiresApproval);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.Contains(reason, review.Reason);
    }

    [Theory]
    [InlineData("read_only", false)]
    [InlineData("risky", true)]
    [InlineData("unclear", true)]
    public async Task OnlyAnExplicitLowImpactCanAvoidEscalation(string impact, bool approval)
    {
        var model = new Model
        {
            Modify = response =>
            {
                var answer = response["answers"]!["impact"]!;
                answer["choice"] = impact;
                answer["probabilities"]!["routine"] = .01;
                answer["probabilities"]![impact] = .97;
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(), false);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.Equal(approval, review.RequiresApproval);
    }

    [Theory]
    [InlineData("read_file", "file_path", "docs/manual.md")]
    [InlineData("grep_search", "path", "reports")]
    [InlineData("save_skill", "name", "daily")]
    [InlineData("execute_shell_command", "command", "rm archive.md")]
    [InlineData("Bash", "command", "ls -la")]
    [InlineData("web_fetch", "url", "https://example.org")]
    public async Task OnlySupportedTargetMetadataIsShared(string tool, string field, string target)
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var fields = new Dictionary<string, string> { [field] = target, ["description"] = "excluded-value" };
        var review = await client.ReviewAsync(new("id", tool, JsonSerializer.Serialize(fields)), true);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.True(review.RequiresApproval);
        var request = Assert.Single(model.Requests);
        Assert.Equal(target, request.GetProperty("state").GetProperty("target").GetString());
        Assert.DoesNotContain("excluded-value", request.GetRawText());
    }

    [Fact]
    public async Task AnExplicitHostTargetIsAlsoScreened()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var custom = new ToolCall("id", "custom_action", """{"payload":"excluded-value"}""");
        Assert.Equal(DecisionStatus.Withheld, (await client.ReviewAsync(custom, false)).Status);
        Assert.Equal(DecisionStatus.Withheld, (await client.ReviewAsync(custom, false, target: ".aws/key")).Status);
        Assert.Equal(DecisionStatus.Withheld, (await client.ReviewAsync(Write(), false, target: "other.md")).Status);
        Assert.Equal(DecisionStatus.Completed, (await client.ReviewAsync(custom, false, target: "report.md")).Status);
        Assert.DoesNotContain("excluded-value", Assert.Single(model.Requests).GetRawText());
    }

    [Theory]
    [InlineData("write_file", "{}")]
    [InlineData("write_file", "null")]
    [InlineData("write_file", "{")]
    [InlineData("write_file", """{"file_path":false}""")]
    [InlineData("write_file", """{"file_path":"a","file_path":"c"}""")]
    [InlineData("write_file", """{"file_path":"a","other":1e999}""")]
    [InlineData("write_file", """{"file_path":"\ud800"}""")]
    [InlineData("write_file", """{"file_path":"file","auth_token":"excluded-value"}""")]
    [InlineData("write_file", """{"file_path":"file","nested":[{"accessKey":"excluded-value"}]}""")]
    [InlineData("write_file", """{"file_path":"~/notes/.env"}""")]
    [InlineData("write_file", """{"file_path":"private_token.md"}""")]
    [InlineData("write_file", """{"file_path":"*"}""")]
    [InlineData("execute_shell_command", """{"command":"echo unsafe"}""")]
    [InlineData("execute_shell_command", """{"command":"ls -la && cat file"}""")]
    [InlineData("execute_shell_command", """{"command":"cat .ssh/id_rsa"}""")]
    [InlineData("execute_shell_command", """{"command":"echo a\necho b"}""")]
    [InlineData("web_fetch", """{"url":"https://user:pass@example.org/"}""")]
    [InlineData("browser", """{"url":"https://example.org/?key=excluded-value"}""")]
    [InlineData("browser", """{"url":"https://example.org/fragment#excluded-value"}""")]
    [InlineData("run_code", """{"code":"print(1)"}""")]
    public async Task SensitiveOrAmbiguousInputsRemainPrivate(string name, string json)
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var result = await client.ReviewAsync(new("id", name, json), false);
        Assert.Equal(DecisionStatus.Withheld, result.Status);
        Assert.True(result.RequiresApproval);
        Assert.Empty(model.Requests);
        Assert.DoesNotContain("excluded-value", result.Reason);
    }

    [Fact]
    public async Task OrdinaryContentFieldsAreNeverProjectedEvenIfTheyContainSecrets()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var review = await client.ReviewAsync(Write(content: "api_key=synthetic-secret"), true);
        Assert.True(review.RequiresApproval);
        Assert.DoesNotContain("synthetic-secret", Assert.Single(model.Requests).GetRawText());
        foreach (string value in new[] { new string('a', 601), "my-api-key", "sk-1234567890abcdefghijkl", "x\0y" })
            Assert.Equal(DecisionStatus.Withheld, (await client.ReviewAsync(Write(value), false)).Status);
        Assert.Single(model.Requests);
    }
}
