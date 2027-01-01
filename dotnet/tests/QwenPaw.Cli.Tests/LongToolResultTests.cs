namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests
{
    [Fact]
    public async Task LongToolResultsAreOptInAndDoNotChangeOrdinaryPruning()
    {
        Assert.False((await CliAsync("scroll")).GetProperty("keep_long_tool_results").GetBoolean());
        var enabled = await CliAsync("scroll", "long-results", "on");
        Assert.True(enabled.GetProperty("keep_long_tool_results").GetBoolean());
        var updated = await CliAsync("scroll", "preview", "off");
        Assert.True(updated.GetProperty("keep_long_tool_results").GetBoolean());
        Assert.False(updated.GetProperty("prune_tool_results").GetBoolean());
        await RunCliAsync(false, "scroll", "long-results", "always");
        Assert.True((await CliAsync("scroll")).GetProperty("keep_long_tool_results").GetBoolean());
        var disabled = await CliAsync("scroll", "long-results", "off");
        Assert.False(disabled.GetProperty("keep_long_tool_results").GetBoolean());
        Assert.False(disabled.GetProperty("prune_tool_results").GetBoolean());
    }
}
