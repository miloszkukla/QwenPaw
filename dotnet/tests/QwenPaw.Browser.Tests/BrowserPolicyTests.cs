using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Browser.Tests;

public sealed partial class BrowserTests
{
    [Fact]
    public async Task OptInIsAgentScopedAndEveryActionRequiresApproval()
    {
        await using var browser = new BrowserService();
        var chat = ChatSpec.Create("desk");
        Assert.Empty(await browser.BindToolsAsync(chat, Token));
        browser.Enable(chat.AgentId);
        Assert.True(browser.IsEnabled("desk"));
        Assert.Empty(await browser.BindToolsAsync(ChatSpec.Create("second"), Token));
        var tool = Assert.Single(await browser.BindToolsAsync(chat, Token));
        Assert.True(tool.Definition.RequiresApproval);
        Assert.Equal("browser", tool.Definition.Name);
        var schema = JsonSerializer.Deserialize<JsonElement>(tool.Definition.Schema);
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.DoesNotContain("evaluate", tool.Definition.Schema);
        Assert.DoesNotContain("cookie", tool.Definition.Schema);
        await browser.DisableAsync(chat.AgentId);
        Assert.False(browser.IsEnabled(chat.AgentId));
        browser.Enable(chat.AgentId);
        var stale = await InvokeAsync(tool, new { action = "pages" }, Token);
        Assert.True(stale.IsError);
        Assert.Contains("revoked", stale.Text);
    }

    [Theory]
    [InlineData("file:///nonexistent.html")]
    [InlineData("javascript:void(0)")]
    [InlineData("chrome://settings")]
    [InlineData("data:text/html,test")]
    [InlineData("http://user:pass@127.0.0.1/")]
    [InlineData("http://localhost")]
    [InlineData("http://localhost.")]
    [InlineData("http://127.1")]
    [InlineData("http://[::1]")]
    [InlineData("https://[::ffff:127.0.0.1]")]
    [InlineData("http://10.12.0.1/")]
    [InlineData("http://172.26.0.1/")]
    [InlineData("http://169.254.1.1/")]
    [InlineData("http://192.168.4.4/")]
    [InlineData("http://example.local/")]
    [InlineData("http://synthetic.internal/")]
    [InlineData("http://123.0.0.1\\@localhost")]
    public async Task RejectsUnsafeDestinationsBeforeLaunch(string url)
    {
        await using var browser = new BrowserService();
        browser.Enable("desk");
        var tool = Assert.Single(await browser.BindToolsAsync(ChatSpec.Create("desk"), Token));
        var denied = await InvokeAsync(tool, new { action = "goto", url }, Token);
        Assert.True(denied.IsError);
        Assert.True(denied.Text.Contains("policy") || denied.Text.Contains("HTTP"), denied.Text);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"action\":\"close\",\"tab_id\":\"t1\"}")]
    [InlineData("{\"action\":\"open\",\"query\":\"ignored\"}")]
    [InlineData("{\"action\":\"press\",\"role\":\"button\",\"key\":\"Control+R\"}")]
    [InlineData("[]")]
    [InlineData("{\"action\":\"evaluate\",\"script\":\"1\"}")]
    [InlineData("{\"action\":\"open\",\"profile\":\"/tmp\"}")]
    [InlineData("{\"action\":\"open\",\"action\":\"close\"}")]
    [InlineData("{\"action\":\"click\"}")]
    [InlineData("{\"action\":\"click\",\"role\":\"button\",\"ref\":\"x\"}")]
    [InlineData("{\"action\":\"fill\",\"selector\":\"input\"}")]
    [InlineData("{\"action\":\"snapshot\",\"value\":\"x\"}")]
    [InlineData("{\"action\":\"goto\"}")]
    [InlineData("{\"action\":\"switch_page\"}")]
    [InlineData("{\"action\":\"new_tab\",\"timeout_ms\":1}")]
    [InlineData("{\"action\":\"new_tab\",\"timeout_ms\":999999}")]
    public async Task RejectsMalformedOrUnsupportedCommands(string json)
    {
        await using var browser = new BrowserService();
        browser.Enable("desk");
        var tool = Assert.Single(await browser.BindToolsAsync(ChatSpec.Create("desk"), Token));
        var error = await tool.Execute(new ToolCall("bad", "browser", json), Token);
        Assert.True(error.IsError);
        Assert.Equal("bad", error.ToolCallId);
    }

    [Theory]
    [InlineData("not an origin")]
    [InlineData("https://*.test")]
    [InlineData("http://host;other.test")]
    [InlineData("data:text/plain,x")]
    [InlineData("http://user@localhost/")]
    [InlineData("http://localhost/path")]
    [InlineData("http://localhost?q=value")]
    [InlineData("http://localhost/#fragment")]
    public async Task RequiresExactOriginGrants(string origin)
    {
        await using var browser = new BrowserService();
        Assert.Throws<ArgumentException>(() => browser.Enable("desk", new BrowserOptions(AllowedOrigins: [origin])));
        Assert.False(browser.IsEnabled("desk"));
    }

    [Fact]
    public async Task HumanHandoffCanOnlyBeResumedByHost()
    {
        await using var browser = new BrowserService();
        var chat = ChatSpec.Create("desk");
        browser.Enable(chat.AgentId);
        var tool = Assert.Single(await browser.BindToolsAsync(chat, Token));
        var paused = await RunAsync(tool, new { action = "handoff", query = "Review the next step" });
        Assert.True(paused.GetProperty("paused").GetBoolean());
        Assert.True((await InvokeAsync(tool, new { action = "snapshot" }, Token)).IsError);
        Assert.False(browser.Resume("other", chat.Id));
        Assert.True(browser.Resume("desk", chat.Id));
        Assert.False(browser.Resume("desk", chat.Id));
        await RunAsync(tool, new { action = "close" });
    }
}
