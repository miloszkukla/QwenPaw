using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Browser.Tests;

public sealed partial class BrowserTests
{
    private const string SkipReason = "A local sandboxed Chromium installation is required.";
    public static bool HasChrome => BrowserService.LocateExecutable() != null;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<ToolBinding> BindAsync(BrowserService browser, LocalSite site, ChatSpec? chat = null)
    {
        chat ??= ChatSpec.Create("desk");
        if (!browser.IsEnabled(chat.AgentId))
            browser.Enable(chat.AgentId, new BrowserOptions(AllowedOrigins: [site.Origin], TimeoutSeconds: 10));
        return Assert.Single(await browser.BindToolsAsync(chat, Token));
    }

    private static Task<ChatMessage> InvokeAsync(ToolBinding tool, object command, CancellationToken token = default) =>
        tool.Execute(new ToolCall("call-1", "browser", JsonSerializer.Serialize(command)), token);

    private static async Task<JsonElement> RunAsync(ToolBinding tool, object command)
    {
        var result = await InvokeAsync(tool, command, Token);
        Assert.False(result.IsError, result.Text);
        Assert.Equal("call-1", result.ToolCallId);
        Assert.Equal("browser", result.ToolName);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task IsolatedChromiumRendersSnapshotsAndPng()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        var page = await RunAsync(tool, new { action = "open", url = site.Origin });
        Assert.Equal("One", page.GetProperty("title").GetString());
        var snapshot = await RunAsync(tool, new { action = "snapshot" });
        string text = snapshot.GetProperty("text").GetString()!;
        Assert.Contains("Case résumé", text);
        Assert.Contains("button Save", text);
        Assert.Contains("textbox Project name", text);
        Assert.DoesNotContain("sensitive-test-value", text);
        var pageImage = await InvokeAsync(tool, new { action = "screenshot" }, Token);
        Assert.False(pageImage.IsError, pageImage.Text);
        var attachment = Assert.Single(pageImage.Attachments!);
        Assert.Equal("image/png", attachment.MediaType);
        var png = Convert.FromBase64String(attachment.DataBase64);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.True(png.Length > 1024);
    }

    [Fact(Skip = SkipReason, SkipUnless = nameof(HasChrome))]
    public async Task FormControlUsesRefsAndLiteralValues()
    {
        await using var site = new LocalSite();
        await using var browser = new BrowserService();
        var tool = await BindAsync(browser, site);
        await RunAsync(tool, new { action = "open", url = site.Origin });
        var snapshot = await RunAsync(tool, new { action = "snapshot", query = "Project name" });
        string text = snapshot.GetProperty("text").GetString()!;
        Assert.DoesNotContain("button", text);
        string reference = Regex.Match(text, @"\[(r\w+-\d+)\] textbox").Groups[1].Value;
        Assert.NotEmpty(reference);
        const string input = "');document.title='other'; // 測試🌲";
        await RunAsync(tool, new { action = "fill", @ref = reference, value = input });
        await RunAsync(tool, new { action = "type", placeholder = "Type a name", value = "!" });
        var field = await RunAsync(tool, new { action = "input_value", label = "Project name" });
        Assert.Equal(input + "!", field.GetProperty("value").GetString());
        await RunAsync(tool, new { action = "click", role = "button", name = "Save" });
        var saved = await RunAsync(tool, new { action = "inner_text", selector = "#output" });
        Assert.Equal(input + "!", saved.GetProperty("value").GetString());
        var page = await RunAsync(tool, new { action = "current_surface" });
        Assert.Equal("One", page.GetProperty("title").GetString());
        await RunAsync(tool, new { action = "snapshot" });
        Assert.True((await InvokeAsync(tool, new { action = "clear", @ref = reference }, Token)).IsError);
        await RunAsync(tool, new { action = "clear", role = "textbox", name = "Project name" });
        var cleared = await RunAsync(tool, new { action = "input_value", label = "Project name" });
        Assert.Equal("", cleared.GetProperty("value").GetString());
    }
}
