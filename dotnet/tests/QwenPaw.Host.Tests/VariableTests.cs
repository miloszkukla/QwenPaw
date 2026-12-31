using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Web;
using QwenPaw.Workspace;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private PawHost WithPrivateVariables(string? key) => new(_root.FullName, _loop) { VariablesKey = () => key };

    [Theory]
    [InlineData("QWENPAW_VARIABLES_KEY")]
    [InlineData("qwenpaw_oauth_key")]
    [InlineData("QWENPAW_MOBILE_KEY")]
    [InlineData("QWENPAW_API_TOKEN")]
    public void LocalCredentialsCannotBeUsedAsConnectorKeys(string name)
    {
        Assert.Throws<ArgumentException>(() => ConnectorEnvironment.Read(name));
        Assert.Throws<ArgumentException>(() => _host.SaveProvider(new("demo", "Demo", ProviderKind.OpenAI,
            "https://example.org/v1", "model", name)));
        Assert.Throws<ArgumentException>(() => _host.SavePowerContext("default", new(new("https://example.org"), name)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task PrivateVariablesReachOnlyTheReviewedShellAndStayOutOfToolOutput(bool isolated, bool replace)
    {
        if (isolated && !(await WorkspaceService.CheckIsolationAsync(Token)).Available) return;
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string selected = "sapphire-" + Guid.NewGuid().ToString("N");
        string other = "amber-" + Guid.NewGuid().ToString("N");
        await using var host = WithPrivateVariables(key);
        host.SaveAgent(host.CurrentAgent with { ShellEnabled = true });
        if (isolated) host.SaveSecurity("default", new(Isolation: WorkspaceIsolation.Required));
        using var variables = host.OpenVariables("default");
        await variables.SetAsync("SELECTED_SAMPLE", selected, true, cancellationToken: Token);
        await variables.SetAsync("EXCLUDED_SAMPLE", other, cancellationToken: Token);
        string command = OperatingSystem.IsWindows()
            ? "echo %SELECTED_SAMPLE% & echo %SELECTED_SAMPLE% 1>&2 & if defined EXCLUDED_SAMPLE echo wrong"
            : "printf '%s' \"$SELECTED_SAMPLE\"; printf '%s' \"$SELECTED_SAMPLE\" >&2; test -z \"$EXCLUDED_SAMPLE\"";
        var chat = host.CreateChat("default");
        _loop.Call = new("show", "execute_shell_command", JsonSerializer.Serialize(new { command }));
        var run = host.Runtime.Start(chat.Id, "Read the sample");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            Assert.Contains("SELECTED_SAMPLE", approval.Warning);
            Assert.DoesNotContain("EXCLUDED_SAMPLE", approval.Warning);
            Assert.DoesNotContain(selected, JsonSerializer.Serialize(approval));
            if (replace) await variables.SetAsync("SELECTED_SAMPLE", "new-value", cancellationToken: Token);
            decided = host.Tasks.Decide(approval, true);
        }
        Assert.True(decided, _loop.Result?.Text);
        var result = Assert.IsType<ChatMessage>(_loop.Result);
        Assert.Equal(replace, result.IsError);
        if (replace)
            Assert.Contains("selection changed", result.Text);
        else
        {
            Assert.Equal(2, result.Text.Split("[redacted]").Length - 1);
            Assert.DoesNotContain("wrong", result.Text);
        }
        var history = JsonSerializer.Serialize(host.Store.History(chat.Id));
        Assert.DoesNotContain(selected, history);
        Assert.DoesNotContain(other, history);
        Assert.DoesNotContain("new-value", history);
        Assert.DoesNotContain(key, history);
        Assert.DoesNotContain(selected, JsonSerializer.Serialize(host.Inbox.Query(chat.AgentId)));
    }

    [Fact]
    public async Task AgentAndRecreatedNameHaveIndependentStoresAndStableRestarts()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var first = WithPrivateVariables(key);
        AgentProfile agent = new("red", "Red", "Review samples.", "codex");
        first.SaveAgent(agent, true);
        using var red = first.OpenVariables(agent.Id);
        await red.SetAsync("COLOR", "coral", true, cancellationToken: Token);
        using var other = first.OpenVariables("default");
        Assert.Empty((await other.ListAsync(Token)).Variables);
        await using var second = WithPrivateVariables(key);
        using var reopened = second.OpenVariables(agent.Id);
        Assert.Equal("coral", await reopened.ReadAsync("COLOR", Token));
        Assert.True(Assert.Single((await reopened.ListAsync(Token)).Variables).AllowShell);
        await first.DeleteAgentAsync(agent.Id);
        Assert.Throws<KeyNotFoundException>(() => first.OpenVariables(agent.Id));
        Assert.Throws<InvalidOperationException>(() => first.Store.VariableScope(agent.Id));
        second.SaveAgent(agent, true);
        using var replacement = first.OpenVariables(agent.Id);
        Assert.Empty((await replacement.ListAsync(Token)).Variables);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!!")]
    [InlineData("YWJjZA==")]
    public async Task MissingOrMalformedKeyCannotInitializeStorage(string? key)
    {
        await using var host = WithPrivateVariables(key);
        Assert.Throws<InvalidOperationException>(() => host.OpenVariables("default"));
        Assert.Null(host.Store.Setting("variable-scope:default"));
        Assert.False(Directory.Exists(Path.Combine(host.Root, "variables")));
    }

    [Theory]
    [InlineData(SearchProvider.Tavily, "TAVILY_API_KEY")]
    [InlineData(SearchProvider.AnySearch, "ANYSEARCH_API_KEY")]
    [InlineData(SearchProvider.Firecrawl, "FIRECRAWL_API_KEY")]
    public async Task PrivateSearchBindsOneNameToOneProviderAndTheLocalAgent(SearchProvider provider, string name)
    {
        Assert.Equal(name, PawHost.SearchKeyName(provider));
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var host = WithPrivateVariables(key);
        var chat = host.CreateChat("default");
        var options = new WebOptions(true, false, provider, PrivateSearchKey: true);
        host.SaveWebOptions(chat.AgentId, options);
        using var variables = host.OpenVariables(chat.AgentId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ResolveSearchKeyAsync(chat, options, name, Token));
        await variables.SetAsync(name, "sample-bearer", cancellationToken: Token);
        Assert.Equal("sample-bearer", await host.ResolveSearchKeyAsync(chat, options, name, Token));
        Assert.False(Assert.Single((await variables.ListAsync(Token)).Variables).AllowShell);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ResolveSearchKeyAsync(chat, options, "OTHER", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ResolveSearchKeyAsync(
            chat with { UserId = "other" }, options, name, Token));
        host.SaveWebOptions(chat.AgentId, options with { PrivateSearchKey = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ResolveSearchKeyAsync(chat, options, name, Token));
        Assert.DoesNotContain("sample-bearer", host.Store.Setting("web:" + chat.AgentId));
    }
}
