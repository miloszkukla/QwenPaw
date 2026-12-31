using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor.Tests;

public sealed class PromptTests : AdvisorFixture
{
    [Fact]
    public void DefaultsMatchTheAgentConfigAndProviderOverridesAreIndependent()
    {
        var options = new AdvisorOptions().Validate();
        Assert.False(options.Enabled);
        Assert.True(options.PlanEnabled && options.FollowupEnabled && options.OnDemandEnabled);
        Assert.Equal(32, options.MaxConsults);
        Assert.Equal(20, options.RecentMessages);
        Assert.Equal("off", options.AdvisorThinking);
        Assert.Equal(new AdvisorIntervention(3, 10, 4, 0, 3), options.Intervention);
        Assert.Equal("primary", options.ResolveAdvisor("primary"));
        Assert.Equal("primary", options.ResolveWorker("primary"));
        Assert.Equal("helper", options.ResolveWorker("primary", "helper"));
        var selected = options with { Enabled = true, AdvisorProviderId = "coach", WorkerProviderId = "worker" };
        Assert.Equal("coach", selected.ResolveAdvisor("primary"));
        Assert.Equal("worker", selected.ResolveWorker("primary", "helper"));
        Assert.Equal("explicit", selected.ResolveWorker("primary", "helper", "explicit"));
        Assert.Equal(selected, JsonSerializer.Deserialize<AdvisorOptions>(JsonSerializer.Serialize(selected)));
        Assert.NotNull(JsonSerializer.Deserialize<AdvisorOptions>("{}")!.Intervention);
    }

    [Fact]
    public void InvalidConfigurationFailsBeforeCallingTheAdvisor()
    {
        var model = new Model("unexpected");
        var session = Session();
        AdvisorOptions[] cases =
        [
            Enabled with { MaxConsults = -1 }, Enabled with { MaxConsults = 257 },
            Enabled with { RecentMessages = 0 }, Enabled with { RecentMessages = 201 },
            Enabled with { AdvisorProviderId = "../x" }, Enabled with { WorkerProviderId = "x\ny" },
            Enabled with { AdvisorThinking = "guess" }, Enabled with { TimeoutSeconds = 0 },
            Enabled with { TimeoutSeconds = 601 }, Enabled with { Intervention = new(ConsecutiveFailures: 0) },
            Enabled with { Intervention = new(WindowSize: 0) }, Enabled with { Intervention = new(WindowFailures: 0) },
            Enabled with { Intervention = new(CooldownSteps: -1) }, Enabled with { Intervention = new(MaxInterventions: -1) }
        ];
        foreach (var options in cases)
        {
            Assert.Throws<ArgumentException>(() => options.Validate());
            Assert.Throws<ArgumentException>(() => session.StartRun(options, model.Ask));
        }
        Assert.Empty(model.Requests);
    }

    [Fact]
    public void ClipKeepsBothEndsAndAvoidsBreakingSurrogatePairs()
    {
        string source = "head" + string.Concat(Enumerable.Repeat("💡", 120)) + "tail";
        for (int limit = 0; limit <= 100; limit++)
        {
            string clipped = AdvisorPrompts.Clip(source, limit);
            Assert.True(clipped.Length <= limit);
            Assert.Equal(clipped, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(clipped)));
            if (limit >= 40)
            {
                Assert.StartsWith("head", clipped);
                Assert.EndsWith("tail", clipped);
                Assert.Contains("omitted", clipped);
            }
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => AdvisorPrompts.Clip(source, -1));
    }

    [Fact]
    public void LatestContextCountsIndividualBlocksAndSkipsPrivateMetadata()
    {
        ChatMessage[] history =
        [
            new(Role.System, "internal instructions"),
            User("earliest user request"),
            new(Role.User, "latest user request", Attachments: [new("file", "text/plain", "asset-content")]),
            new(Role.Assistant, "worker action", [new("a", "read_file", "first"),
                new("b", "glob_search", "second", "signature")], Reasoning: "private reasoning"),
            new(Role.Tool, "No files found", ToolCallId: "b", ToolName: "glob_search"),
            User("synthetic continuation") with { ContextTag = "loop_continuation" }
        ];
        Assert.Equal("latest user request", AdvisorPrompts.LatestTask(history));
        var all = AdvisorPrompts.Recent(history);
        Assert.Contains("worker action", all);
        Assert.Contains("FAILED", all);
        foreach (string hidden in new[] { "internal instructions", "asset-content", "signature", "private reasoning",
                     "synthetic continuation" })
            Assert.DoesNotContain(hidden, all);
        var latest = AdvisorPrompts.Recent(history, 2);
        Assert.Contains("second", latest);
        Assert.Contains("No files found", latest);
        Assert.DoesNotContain("first", latest);
        Assert.DoesNotContain("worker action", latest);
    }

    [Fact]
    public void AdvisorAndDelegationToolsAreRemovedFromPlanning()
    {
        var tools = new[] { "consult_advisor", "consult_advisor_followup", "list_agents", "chat_with_agent",
            "submit_to_agent", "get_token_usage", "spawn_subagent", "send_file_to_user", "delegate_external_agent" }
            .Select(name => new ToolDefinition(name, "hidden tool", "hidden schema"));
        string names = AdvisorPrompts.ToolList([.. tools, new("read_file", "Read data", "hidden schema")]);
        Assert.Contains("read_file", names);
        Assert.DoesNotContain("hidden", names);
        Assert.DoesNotContain("consult_advisor", names);
    }

    [Fact]
    public void PromptAndReplyBoundsCoverEverySection()
    {
        string content = new string('p', 100000);
        var definitions = Enumerable.Range(0, 200).Select(i => new ToolDefinition("read_" + i, content, content)).ToArray();
        var history = Enumerable.Repeat(User(content), 200).ToArray();
        Assert.InRange(AdvisorPrompts.Recent(history, 200).Length, 1, 16384);
        Assert.InRange(AdvisorPrompts.ToolList(definitions).Length, 1, 8192);
        Assert.InRange(AdvisorPrompts.Plan(content, definitions, content).Length, 1, 26000);
        Assert.InRange(AdvisorPrompts.Consult(content, content, content, content, 1, 32).Length, 1, 36000);
        Assert.InRange(AdvisorPrompts.Followup(content, content, content, new("window", "stuck", 4, 1, 3, 4), 3).Length,
            1, 34000);
        Assert.InRange(AdvisorPrompts.SystemPrompt(content).Length, 1, 5600);
    }

    [Fact]
    public async Task CommonCredentialFieldsAreMaskedAcrossPromptsAndTranscripts()
    {
        var session = Session();
        var model = new Model("Keep the API_KEY=private-answer safe.", "Use a different approach.");
        var run = session.StartRun(Enabled, model.Ask, "password=private-listing", "Bearer private-guidance");
        var task = User("Check the output for access_token=private-user");
        await run.BeforeStepAsync([task], [new("read_file", "x-api-key: private-description", "{}")]);
        await run.BeforeStepAsync([task,
            new(Role.Assistant, "called", [new("id", "read_file", """{"password":"private-arguments"}""")]),
            new(Role.Tool, "Authorization: Bearer private-tool", ToolCallId: "id", ToolName: "read_file")], []);
        await run.ConsultAsync(Question("Is token=private-question recorded?"));
        Assert.All(model.Requests, request =>
        {
            Assert.DoesNotContain("private-", request.Prompt);
            Assert.DoesNotContain("private-", request.System);
        });
        Assert.DoesNotContain("private-", session.Plan);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(session.Transcript));
        Assert.Contains("[redacted]", session.Plan);
    }

    [Fact]
    public void InvalidEscapedUnicodeDoesNotBreakFailureAccounting()
    {
        Assert.False(AdvisorFailureDetector.Classify("browser", "{\"title\":\"\\uD800\"}").IsFailure);
        var handler = new AdvisorTrigger(new(ConsecutiveFailures: 1));
        Assert.NotNull(handler.Observe("read_file", "{\"\\uD800\":1}", "failed", true));
    }
}