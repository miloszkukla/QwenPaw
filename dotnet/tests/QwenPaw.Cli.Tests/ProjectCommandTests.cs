using QwenPaw.Host;

namespace QwenPaw.Cli.Tests;

public sealed partial class ProfileCommandTests
{
    [Fact]
    public async Task ProjectTurnsRequireInteractiveReviewBeforeCreatingAChat()
    {
        var failure = await RunCliAsync(false, "chat", "--project", ".", "Read the project");
        Assert.Contains("interactive terminal", failure.GetString());
        await using var host = new PawHost(Profile);
        Assert.Empty(host.Store.Chats("default", includeArchived: true));
        Assert.Empty(host.Store.Runs());
    }

    [Theory]
    [InlineData("--tool")]
    [InlineData("--project")]
    [InlineData("--chrome-tab")]
    [InlineData("--trust-mcp")]
    [InlineData("--trust-cloud")]
    [InlineData("--no-tools")]
    [InlineData("--scroll-only")]
    [InlineData("--trust-acp")]
    [InlineData("--browser-origin")]
    [InlineData("--visual")]
    [InlineData("--skill-only")]
    public async Task ProjectTurnsRejectOtherModesBeforeConnecting(string flag)
    {
        var failure = await RunCliAsync(false, "chat", "--project", ".", flag, "not-a-grant");
        Assert.Contains("without other tools or task modes", failure.GetString());
    }

    [Fact]
    public async Task TerminalAcceptsOnlyOneDirectory()
    {
        var failure = await RunCliAsync(false, "tui", ".", "extra");
        Assert.Contains("tui [directory]", failure.GetString());
    }
}
