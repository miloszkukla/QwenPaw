namespace QwenPaw.Advisor.Tests;

public sealed class TriggerTests
{
    [Theory]
    [InlineData("  Command failed with exit code 1.")]
    [InlineData("Input validation failed for write_file")]
    [InlineData("Error: The file is missing.")]
    [InlineData("[RETRYABLE] browser worker terminated")]
    [InlineData("ToolNotFoundError: unknown tool")]
    [InlineData("Approval for 'Write' timed out.")]
    [InlineData("web_search() got an unexpected keyword argument")]
    [InlineData("governance: 'Bash' is denied by policy")]
    [InlineData("{\"ok\":false,\"error\":\"gone\"}")]
    [InlineData("{\n \"ok\": false\n}")]
    public void StructuredFailuresAreIndependentOfToolName(string output)
    {
        var result = AdvisorFailureDetector.Classify("read_file", output);
        Assert.True(result.IsFailure);
        Assert.Equal("structured", result.Layer);
        Assert.NotEmpty(result.Label);
    }

    [Theory]
    [InlineData("execute_shell_command", "[FAIL] T01 check")]
    [InlineData("execute_shell_command", "Tests FAILED safely")]
    [InlineData("execute_shell_command", "Traceback (most recent call last)")]
    [InlineData("execute_shell_command", "AssertionError: missing")]
    [InlineData("execute_shell_command", "ok\n[stderr]\nprogram: not found")]
    [InlineData("browser", "{\"ok\":true,\"url\":\"https://example.invalid/404\"}")]
    [InlineData("browser", "{\"ok\":true,\"title\":\"Forbidden\"}")]
    [InlineData("grep_search", "No matches found for pattern x")]
    [InlineData("glob_search", "No files found")]
    [InlineData("web_search", "No results")]
    [InlineData("web_search", "Rate limit reached")]
    [InlineData("web_search", "429 too many requests")]
    [InlineData("web_search", "Quota exceeded")]
    public void SemanticFailuresAreScopedToTheProducingTool(string tool, string output)
    {
        var result = AdvisorFailureDetector.Classify(tool, output);
        Assert.True(result.IsFailure);
        Assert.Equal("semantic", result.Layer);
        Assert.False(AdvisorFailureDetector.Classify("read_file", output).IsFailure);
    }

    [Theory]
    [InlineData("read_file", "The docs mention ToolNotFoundError and Error: as examples.")]
    [InlineData("read_file", "Examples of Command failed output")]
    [InlineData("browser", "{\"ok\":true,\"snapshot\":\"404 Not Found\"}")]
    [InlineData("browser", "{\"ok\":true,\"title\":\"Reference\",\"url\":\"https://example.invalid/document\"}")]
    [InlineData("browser_use", "{\"title\":\"404 Not Found\"}")]
    [InlineData("write_file", "{\"ok\":true}")]
    [InlineData("grep_search", "Found 14 matches")]
    [InlineData("execute_shell_command", "All tests passed.")]
    public void NormalResultsStayHealthyUnlessTheNativeToolReportedAnError(string tool, string output)
    {
        Assert.False(AdvisorFailureDetector.Classify(tool, output).IsFailure);
        Assert.True(AdvisorFailureDetector.Classify(tool, output, true).IsFailure);
    }

    [Fact]
    public void DefaultStreakTriggersAtThreeAndComparesNestedArgumentsByValue()
    {
        var trigger = new AdvisorTrigger();
        Assert.Null(trigger.Observe("read_file", """{"b":{"y":2,"x":1},"a":[2,1]}""", "Error: missing"));
        Assert.Null(trigger.Observe("read_file", """{"a":[2,1],"b":{"y":2,"x":1}}""", "missing", true));
        var signal = trigger.Observe("read_file", """{ "a": [2,1], "b": {"x":1, "y":2} }""", "Error: missing");
        Assert.Equal(new AdvisorTriggerEvent("consecutive", "stuck", 2, 1, 3, 3), signal);
        Assert.Null(trigger.Observe("read_file", "{}", "Error: again"));
        Assert.Null(trigger.Observe("read_file", "{}", "Error: again"));
    }

    [Fact]
    public void ScatteredFailuresTriggerOnlyInsideTheConfiguredWindow()
    {
        var trigger = new AdvisorTrigger(new(ConsecutiveFailures: 8, WindowSize: 5, WindowFailures: 3));
        foreach (bool failed in new[] { true, false, false, false, true, true })
            Assert.Null(trigger.Observe("tool", "{}", "", failed));
        var signal = trigger.Observe("tool", "different", "", true);
        Assert.Equal(new AdvisorTriggerEvent("window", "struggling", 6, 1, 3, 5), signal);
    }

    [Fact]
    public void CooldownWaitsTheRequestedStepsAndBudgetSurvivesCounterResets()
    {
        var trigger = new AdvisorTrigger(new(ConsecutiveFailures: 1, CooldownSteps: 2, MaxInterventions: 2));
        Assert.NotNull(trigger.Observe("read_file", "{}", "Error: failed"));
        Assert.Null(trigger.Observe("read_file", "{}", "Error: failed"));
        Assert.Null(trigger.Observe("read_file", "{}", "Error: failed"));
        var next = trigger.Observe("read_file", "{}", "Error: failed");
        Assert.Equal(2, next!.InterventionIndex);
        Assert.Equal(3, next.Failures);
        Assert.True(trigger.Exhausted);
        trigger.ResetCounters();
        for (int i = 0; i < 10; i++)
            Assert.Null(trigger.Observe("read_file", "{}", "Error: failed"));
        Assert.Equal(2, trigger.Interventions);
    }

    [Fact]
    public void NeitherAdvisorExchangesNorDisabledBudgetsTriggerAnAutomaticCall()
    {
        var trigger = new AdvisorTrigger(new(MaxInterventions: 0));
        Assert.Null(trigger.Observe("consult_advisor", null, "Error: failed", true));
        Assert.Null(trigger.Observe("consult_advisor_followup", null, "Error: failed", true));
        Assert.Equal(0, trigger.Steps);
        Assert.True(trigger.Exhausted);
        for (int i = 0; i < 20; i++)
            Assert.Null(trigger.Observe("read_file", "{}", "Error: failed"));
    }
}