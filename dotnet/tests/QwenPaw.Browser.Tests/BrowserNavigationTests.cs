using QwenPaw.Core;

namespace QwenPaw.Browser.Tests;

public sealed partial class BrowserTests
{
    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task HistoryAndTabSelectionStayInOneChat()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        var page = await RunAsync(tool, new { action = "open", url = site.Origin });
        string tab = page.GetProperty("tab_id").GetString()!;
        var local = await RunAsync(tool, new { action = "goto", url = site.Origin + "/#sample" });
        Assert.EndsWith("#sample", local.GetProperty("url").GetString());
        var basePage = await RunAsync(tool, new { action = "go_back" });
        Assert.Equal(site.Origin + "/", basePage.GetProperty("url").GetString());
        var next = await RunAsync(tool, new { action = "goto", url = site.Origin + "/next" });
        Assert.Equal("Two", next.GetProperty("title").GetString());
        var back = await RunAsync(tool, new { action = "go_back" });
        Assert.Equal("One", back.GetProperty("title").GetString());
        var forward = await RunAsync(tool, new { action = "go_forward" });
        Assert.Equal("Two", forward.GetProperty("title").GetString());
        var reload = await RunAsync(tool, new { action = "reload" });
        Assert.Equal("Two", reload.GetProperty("title").GetString());
        var other = await RunAsync(tool, new { action = "new_tab", url = site.Origin });
        string second = other.GetProperty("tab_id").GetString()!;
        Assert.NotEqual(tab, second);
        var listing = await RunAsync(tool, new { action = "pages" });
        Assert.Equal(2, listing.GetProperty("tabs").GetArrayLength());
        var selected = await RunAsync(tool, new { action = "switch_page", tab_id = tab });
        Assert.Equal("Two", selected.GetProperty("title").GetString());
        await RunAsync(tool, new { action = "close_page", tab_id = second });
        Assert.True((await InvokeAsync(tool, new { action = "switch_page", tab_id = second }, Token)).IsError);
        var remaining = await RunAsync(tool, new { action = "pages" });
        Assert.Equal(tab, Assert.Single(remaining.GetProperty("tabs").EnumerateArray()).GetProperty("tab_id").GetString());
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task ControlsSupportMouseKeysAndVisibility()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        await RunAsync(tool, new { action = "open", url = site.Origin });
        var matches = await RunAsync(tool, new { action = "count", selector = "button" });
        Assert.Equal(2, matches.GetProperty("count").GetInt32());
        var hidden = await RunAsync(tool, new { action = "is_visible", selector = "#hidden" });
        Assert.False(hidden.GetProperty("value").GetBoolean());
        var disabled = await RunAsync(tool, new { action = "is_enabled", text = "Disabled" });
        Assert.False(disabled.GetProperty("value").GetBoolean());
        Assert.True((await InvokeAsync(tool, new { action = "click", role = "button" }, Token)).IsError);
        Assert.True((await InvokeAsync(tool, new { action = "click", text = "Disabled" }, Token)).IsError);
        await RunAsync(tool, new { action = "hover", role = "checkbox" });
        await RunAsync(tool, new { action = "check", label = "Active" });
        var marker = await RunAsync(tool, new { action = "count", selector = "#flag:checked" });
        Assert.Equal(1, marker.GetProperty("count").GetInt32());
        await RunAsync(tool, new { action = "uncheck", selector = "#flag" });
        await RunAsync(tool, new { action = "press", role = "checkbox", key = "Space" });
        var pressed = await RunAsync(tool, new { action = "count", selector = "#flag:checked" });
        Assert.Equal(1, pressed.GetProperty("count").GetInt32());
        await RunAsync(tool, new { action = "select_option", selector = "#sort", value = "new" });
        var value = await RunAsync(tool, new { action = "input_value", selector = "#sort" });
        Assert.Equal("new", value.GetProperty("value").GetString());
        await RunAsync(tool, new { action = "scroll", text = "More" });
        await RunAsync(tool, new { action = "focus", text = "More" });
        await RunAsync(tool, new { action = "blur", text = "More" });
        var box = await RunAsync(tool, new { action = "bounding_box", text = "More" });
        Assert.True(box.GetProperty("box").GetProperty("width").GetDouble() > 0);
        await RunAsync(tool, new { action = "click", text = "More" });
        await RunAsync(tool, new { action = "wait_for", role = "heading", name = "Another page" });
        var current = await RunAsync(tool, new { action = "current_surface" });
        Assert.Equal("Two", current.GetProperty("title").GetString());
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task SensitiveFieldsAndInvalidSelectorsAreRefused()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        await RunAsync(tool, new { action = "open", url = site.Origin });
        foreach (string selector in new[] { "#secret", "#code", "#upload" })
        {
            foreach (string action in new[] { "input_value", "focus", "click", "fill", "press" })
            {
                var response = await InvokeAsync(tool, new { action, selector, value = action == "fill" ? "test" : null,
                    key = action == "press" ? "Enter" : null }, Token);
                Assert.True(response.IsError, response.Text);
                Assert.Contains("handoff", response.Text);
                Assert.DoesNotContain("sensitive-test-value", response.Text);
            }
        }
        var invalid = await InvokeAsync(tool, new { action = "click", selector = "input[" }, Token);
        Assert.True(invalid.IsError);
        Assert.Contains("selector", invalid.Text);
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task OriginPolicyCoversRedirectsAndCrossOriginImages()
    {
        await using var foreign = new LocalSite();
        await using var site = new LocalSite { OtherOrigin = foreign.Origin };
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        var page = await RunAsync(tool, new { action = "open", url = site.Origin + "/image" });
        Assert.Equal("Guard", page.GetProperty("title").GetString());
        Assert.Empty(foreign.Requests);
        var denied = await InvokeAsync(tool, new { action = "goto", url = site.Origin + "/redirect" }, Token);
        Assert.True(denied.IsError, denied.Text);
        Assert.Contains("/redirect", site.Requests);
        Assert.Empty(foreign.Requests);
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task PopupDoesNotEscapeTheBrowserPolicy()
    {
        await using var foreign = new LocalSite();
        await using var site = new LocalSite { OtherOrigin = foreign.Origin };
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        await RunAsync(tool, new { action = "open", url = site.Origin + "/popup" });
        await RunAsync(tool, new { action = "click", text = "Open" });
        await Task.Delay(TimeSpan.FromMilliseconds(150), Token);
        var pages = await RunAsync(tool, new { action = "pages" });
        Assert.Single(pages.GetProperty("tabs").EnumerateArray());
        Assert.Empty(foreign.Requests);
    }
}
