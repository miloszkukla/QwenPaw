namespace QwenPaw.OpenUI.Tests;

public class MarkdownTests
{
    [Fact]
    public void CompleteFencesSplitWithoutRewritingSurroundingMarkdown()
    {
        const string answer = "Before\r\n```openui-lang\r\nroot = TextContent(\"甲\")\r\n```\r\n" +
            "**Between**\n   ~~~openui-lang \t\nroot=TextContent(\"乙\")\n~~~~\nAfter";
        var parts = OpenUiParser.SplitMarkdown(answer);
        Assert.Collection(parts,
            first => Assert.Equal(new OpenUiSegment(false, "Before\r\n"), first),
            firstUi => Assert.Equal(new OpenUiSegment(true, "root = TextContent(\"甲\")\r\n"), firstUi),
            second => Assert.Equal(new OpenUiSegment(false, "**Between**\n"), second),
            secondUi => Assert.Equal(new OpenUiSegment(true, "root=TextContent(\"乙\")\n"), secondUi),
            last => Assert.Equal(new OpenUiSegment(false, "After"), last));
        var documents = parts.Where(p => p.IsOpenUi).Select(p => OpenUiParser.Parse(p.Text).Root.Text);
        Assert.Equal(["甲", "乙"], documents);
    }

    [Theory]
    [InlineData("````text\n```openui-lang\nroot = TextContent(1)\n```\n````")]
    [InlineData("~~~markdown\n```openui-lang\nroot = TextContent(1)\n```\n~~~")]
    [InlineData("```openui-lang\nroot = TextContent(1)")]
    [InlineData("```openui-lang\nroot = TextContent(1)\n``` end")]
    [InlineData("````openui-lang\nroot = TextContent(1)\n```")]
    [InlineData("```openui-lang\nroot = TextContent(1)\n~~~")]
    [InlineData("```openui-lang title\nroot = TextContent(1)\n```")]
    [InlineData("    ```openui-lang\nroot = TextContent(1)\n    ```")]
    [InlineData("> ```openui-lang\n> root = TextContent(1)\n> ```")]
    [InlineData("Inline ```openui-lang content```")]
    [InlineData("```javascript\nalert(1)\n```")]
    [InlineData("```openui\nroot = Input(\"name\")\n```")]
    public void NonActiveFencesRemainInert(string markdown)
    {
        var part = Assert.Single(OpenUiParser.SplitMarkdown(markdown));
        Assert.False(part.IsOpenUi);
        Assert.Equal(markdown, part.Text);
    }

    [Fact]
    public void OuterExampleDoesNotConsumeAnActiveFollowingBlock()
    {
        const string example = "````text\n```openui-lang\nroot = TextContent(1)\n```\n````\n";
        const string active = "```openui-lang\nroot=TextContent(2)\n```";
        var parts = OpenUiParser.SplitMarkdown(example + active);
        Assert.Equal(new OpenUiSegment(false, example), parts[0]);
        Assert.Equal(new OpenUiSegment(true, "root=TextContent(2)\n"), parts[1]);
    }

    [Fact]
    public void BlockAndMessageBudgetsPreserveOverflowAsMarkdown()
    {
        const string active = "```openui-lang\nroot=TextContent(1)\n```\n";
        var answer = string.Concat(Enumerable.Repeat(active, OpenUiParser.MaximumBlocks + 2));
        var parts = OpenUiParser.SplitMarkdown(answer);
        Assert.Equal(OpenUiParser.MaximumBlocks, parts.Count(p => p.IsOpenUi));
        Assert.Equal(new OpenUiSegment(false, active + active), parts[^1]);
        var large = "```openui-lang\n" + new string('x', 65537) + "\n```\n";
        Assert.Equal(new OpenUiSegment(false, large), Assert.Single(OpenUiParser.SplitMarkdown(large)));
        var oversized = active + new string('a', 1_048_576);
        Assert.Equal(new OpenUiSegment(false, oversized), Assert.Single(OpenUiParser.SplitMarkdown(oversized)));
    }

    [Fact]
    public void DataOperationsAndCommentsAreCultureIndependent()
    {
        var program = """
            // A local, explicit numeric expression.
            root = Stack([
              TextContent("Total: " + (@Sum(values) + 2 * -3)),
              TextContent(@Round(@Average(values), 2)),
              TextContent(@Max(values) - @Min(values)),
              TextContent(@Count(values)),
              TextContent(@Length("abcd")),
              TextContent(5 % 3),
            ])
            values = [1.25, 2.5, 6.25] // exact decimal and array
            """;
        var nodes = OpenUiParser.Parse(program).Root.Children;
        Assert.Equal(["Total: 4", "3.33", "5", "3", "4", "2"], nodes.Select(node => node.Text));
    }
}
