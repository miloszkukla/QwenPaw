using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace QwenPaw.Api.Tests;

public sealed class HttpTests
{
    [Fact]
    public async Task OnlyHealthIsAnonymousAndRequestsRequireALoopbackHostAndOrigin()
    {
        await using var host = await RunningApi.Open();
        var client = host.Http;
        Assert.Equal("127.0.0.1", client.BaseAddress!.Host);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal("ok", (await host.Get("healthz")).GetProperty("status").GetString());
        using var missing = await client.GetAsync("chats", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("Bearer", Assert.Single(missing.Headers.WwwAuthenticate).Scheme);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("agents", TestContext.Current.CancellationToken)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RunningApi.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("agents", TestContext.Current.CancellationToken)).StatusCode);
        client.DefaultRequestHeaders.Host = "other.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("agents", TestContext.Current.CancellationToken)).StatusCode);
        client.DefaultRequestHeaders.Host = null;
        client.DefaultRequestHeaders.Add("Origin", "https://unrelated.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("agents", TestContext.Current.CancellationToken)).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("agents", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task AgentCreationRejectsExternalRootsAndShellAccessAndModelsHideSecrets()
    {
        await using var host = await RunningApi.Open();
        var models = await host.Http.GetStringAsync("models", TestContext.Current.CancellationToken);
        Assert.Contains("provider.example", models);
        foreach (var secret in new[] { "hidden-password", "private-path", "hidden-query", "PRIVATE_KEY_NAME" })
            Assert.DoesNotContain(secret, models);

        var body = new { id = "third", name = "Third" };
        await host.Post("agents", body);
        Assert.Equal("Third", (await host.Get("agents/third")).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await host.Http.PostAsJsonAsync("agents", body, TestContext.Current.CancellationToken)).StatusCode);
        var shell = await host.Http.PutAsJsonAsync("agents/third", new { shell_enabled = true }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, shell.StatusCode);
        var root = await host.Http.PutAsJsonAsync("agents/third", new { workspace_dir = "/tmp" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, root.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Http.DeleteAsync("agents/default", TestContext.Current.CancellationToken)).StatusCode);
        Assert.True((await host.Http.DeleteAsync("agents/third", TestContext.Current.CancellationToken)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Http.GetAsync("agents/third", TestContext.Current.CancellationToken)).StatusCode);
    }
}
