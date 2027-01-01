using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    private static string ScrollParitySummary(string state, string decisions = "(none)") =>
        $"## Active Task\nValidate the build\nStatus: in_progress\n## Current State\n{state}\n" +
        $"## Constraints\n(none)\n## Decisions\n{decisions}\n## Open Work\n(none)";

    // Match parse_plain_markdown and validate_summary_quality in the upstream
    // continuation_summary.py. A malformed replacement must not become trusted.
    [Theory]
    [InlineData("", "- Keep the report")]
    [InlineData("Missing bullet", "(none)")]
    [InlineData("(none)\n- Ready", "(none)")]
    [InlineData("(none)", "(none)")]
    [InlineData("- First check passed", "* FIRST   check\tpassed")]
    public void ScrollParityMalformedStateIsRejected(string state, string decisions)
    {
        var candidate = ScrollParitySummary(state, decisions);
        Assert.NotNull(ContinuationSummary.CheckStructure(candidate, new CharacterCounter()));
    }

    [Fact]
    public void ScrollParityFactLimitAppliesAcrossAllSections()
    {
        var state = string.Join('\n', Enumerable.Range(1, 99).Select(i => "- Check " + i));
        var counter = new CharacterCounter();
        Assert.Null(ContinuationSummary.CheckStructure(ScrollParitySummary(state, "- Confirmed"), counter));
        Assert.NotNull(ContinuationSummary.CheckStructure(ScrollParitySummary(state, "- Confirmed\n- Posted"), counter));
    }

    [Fact]
    public async Task ScrollParityFocusIsRedactedAndCannotAuthorizeAnInventedIdentifier()
    {
        Add(new ChatMessage(Role.User, "Validate the build for #123")
        {
            CreatedAt = new DateTimeOffset(2026, 7, 22, 10, 30, 45, TimeSpan.FromHours(-7))
        });
        Add(new(Role.Assistant, "", [new("job", "inspect", "{\"token\":\"fixture-argument-value\"}")]));
        Add(new(Role.Tool, "Build #123 passed. password=fixture-output-value", ToolCallId: "job", ToolName: "inspect"));
        Add(new(Role.User, "Next item"));

        var manager = Manager();
        var prompts = new List<string>();
        var corrected = ScrollParitySummary("- Build #123 passed");
        await manager.PrepareAsync(_provider with { ContextSize = 8000 }, "", [], (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(prompts.Count == 1 ? ScrollParitySummary("- Build #999 passed") : corrected);
        }, force: true, focus: "Prioritize #999. token=fixture-focus-value", cancellationToken: Token);

        Assert.Equal(2, prompts.Count);
        Assert.All(prompts, prompt =>
        {
            Assert.Contains("Prioritize #999", prompt);
            Assert.Contains("2026-07-22T17:30:45", prompt);
            Assert.Contains("Build #123 passed", prompt);
            Assert.DoesNotContain("fixture-", prompt);
        });
        Assert.Equal(corrected, manager.State.Summary?.Markdown);
        var restored = await Manager().PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.DoesNotContain(restored.Messages, m => m.Text.Contains("#999", StringComparison.Ordinal));
    }
}
