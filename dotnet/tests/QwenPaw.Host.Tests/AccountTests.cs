using System.Text.Json;
using QwenPaw.Authorization;
using QwenPaw.Core;

namespace QwenPaw.Host.Tests;

public sealed class AccountTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-accounts-");
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public AccountTests() => _host = new(_root.FullName);
    private static Task NoBrowser(Uri uri, CancellationToken token) =>
        throw new InvalidOperationException("The browser must stay closed.");

    [Fact]
    public async Task RejectsWrongOwnerUnsupportedTransportAndEditedEndpointsBeforeLaunchingAuthorization()
    {
        var access = _host.Accounts;
        Assert.False((await access.StatusAsync("default", "example", false, Token)).Authorized);
        await Assert.ThrowsAsync<ArgumentException>(() => access.SignInAsync("default", "example",
            OAuthOptions.OpenRouter("someone", "example"), NoBrowser, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.SignInAsync("default", "codex",
            OAuthOptions.OpenRouter("default", "codex"), NoBrowser, Token));
        _host.SaveProvider(new("wrong", "HTTP service", ProviderKind.OpenAI, "https://example.org/v1", "demo"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.SignInAsync("default", "wrong",
            OAuthOptions.OpenRouter("default", "wrong"), NoBrowser, Token));
        _host.SaveConnector("default", new("tools", "https://example.org/mcp"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.SignInAsync("default", "tools",
            OAuthOptions.Mcp("default", "tools", new("https://example.org/other")), NoBrowser, Token));
        Assert.Null(access.Selected("default", "tools", true));
    }

    [Fact]
    public async Task RestoredMetadataDoesNotGrantAccessOrFallBackToAnEnvironmentCredential()
    {
        var provider = new ProviderProfile("router", "Router", ProviderKind.OpenAI,
            "https://openrouter.ai/api/v1", "demo", "PAW_TEST_ROUTER");
        _host.SaveProvider(provider);
        var options = OAuthOptions.OpenRouter("default", provider.Id, 35);
        _host.Store.SetSetting("login:default:provider:router",
            JsonSerializer.Serialize(new { options, encrypted = false }, PawHost.Json));
        Assert.Equal(options, _host.Accounts.Selected("default", "router"));
        Assert.Null(_host.Accounts.Selected("default", "router", true));
        Assert.Null(_host.Accounts.Selected("other", "router"));
        var result = await _host.Accounts.StatusAsync("default", "router", false, Token);
        Assert.False(result.Authorized);
        var missing = await Assert.ThrowsAsync<OAuthException>(() =>
            _host.Models.ListModelsAsync("default", provider, Token));
        Assert.Equal(OAuthFailure.SignInRequired, missing.Failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.Models.ListModelsAsync("default",
            provider with { BaseUrl = "https://example.org" }, Token));
        await _host.Accounts.SignOutAsync("default", "router", false, Token);
        Assert.Null(_host.Accounts.Selected("default", "router"));
    }

    [Fact]
    public async Task ARemovedConnectorCannotReuseScopedLoginMetadata()
    {
        var options = OAuthOptions.Mcp("default", "tools", new("https://example.org/mcp"), "public");
        _host.SaveConnector("default", new("tools", options.Key.Resource.AbsoluteUri));
        _host.Store.SetSetting("login:default:mcp:tools", JsonSerializer.Serialize(new { options, encrypted = false }, PawHost.Json));
        Assert.Equal(options, _host.Accounts.Selected("default", "tools", true));
        await _host.RemoveConnectorAsync("default", "tools");
        Assert.Null(_host.Accounts.Selected("default", "tools", true));
        Assert.Empty(_host.Connectors("default"));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }
}
