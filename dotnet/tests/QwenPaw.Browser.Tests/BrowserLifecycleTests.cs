using QwenPaw.Core;

namespace QwenPaw.Browser.Tests;

public sealed partial class BrowserTests
{
    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task BrowserStorageIsPrivateToAgentAndChatAndRemovedOnClose()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var chat = ChatSpec.Create("desk");
        var first = await BindAsync(browser, site, chat);
        var second = await BindAsync(browser, site, ChatSpec.Create("desk"));
        var third = await BindAsync(browser, site, chat with { AgentId = "other" });
        await RunAsync(first, new { action = "open", url = site.Origin + "/store" });
        var open = new { action = "open", url = site.Origin + "/state" };
        var read = new { action = "inner_text", selector = "#out" };
        await RunAsync(second, open);
        Assert.Equal("empty", (await RunAsync(second, read)).GetProperty("value").GetString());
        await RunAsync(second, new { action = "close" });
        await RunAsync(third, open);
        Assert.Equal("empty", (await RunAsync(third, read)).GetProperty("value").GetString());
        await browser.DisableAsync("other");
        await RunAsync(first, open);
        Assert.Equal("retained", (await RunAsync(first, read)).GetProperty("value").GetString());
        await browser.CloseAsync(chat.AgentId, chat.Id);
        await RunAsync(first, open);
        Assert.Equal("empty", (await RunAsync(first, read)).GetProperty("value").GetString());
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task CallerCancellationClosesInFlightNavigationButNotAgentGrant()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = InvokeAsync(tool, new { action = "open", url = site.Origin + "/slow" }, cancel.Token);
        await site.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.True(browser.IsEnabled("desk"));
        var response = await InvokeAsync(tool, new { action = "pages" }, Token);
        Assert.True(response.IsError);
        Assert.Contains("Open", response.Text);
        var reopened = await RunAsync(tool, new { action = "open", url = site.Origin });
        Assert.Equal("One", reopened.GetProperty("title").GetString());
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task GrantRevocationStopsInFlightActionAndQueuedWork()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        var blocked = InvokeAsync(tool, new { action = "open", url = site.Origin + "/slow" }, Token);
        await site.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
        var queued = InvokeAsync(tool, new { action = "goto", url = site.Origin + "/next" }, Token);
        await browser.DisableAsync("desk").WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True((await blocked).IsError);
        Assert.True((await queued).IsError);
        Assert.DoesNotContain("/next", site.Requests);
        Assert.False(browser.IsEnabled("desk"));
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task TimedOutWaitEndsSession()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        await RunAsync(tool, new { action = "open", url = site.Origin });
        var wait = await InvokeAsync(tool, new { action = "wait_for", selector = "#missing", timeout_ms = 250 }, Token);
        Assert.True(wait.IsError);
        Assert.Contains("timed out", wait.Text);
        Assert.True((await InvokeAsync(tool, new { action = "snapshot" }, Token)).IsError);
    }
}
