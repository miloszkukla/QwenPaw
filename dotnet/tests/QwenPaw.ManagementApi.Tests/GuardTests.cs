using System.Net;

namespace QwenPaw.ManagementApi.Tests;

public sealed class GuardTests
{
    [Fact]
    public async Task ManagementRoutesRequireLocalBearerAuthAndConsistentScope()
    {
        await using var api = await DesktopServer.Open();
        api.Http.DefaultRequestHeaders.Authorization = null;
        await api.Send(HttpMethod.Get, "cron/jobs", expected: HttpStatusCode.Unauthorized);
        await api.Send(HttpMethod.Post, "agents/default/advisor-mode", new { enabled = true, confirm = true },
            HttpStatusCode.Unauthorized);
        api.Http.DefaultRequestHeaders.Authorization = new("Bearer", DesktopServer.Token);
        api.Http.DefaultRequestHeaders.Add("Origin", "https://untrusted.invalid");
        await api.Send(HttpMethod.Get, "config/scroll", expected: HttpStatusCode.Forbidden);
        api.Http.DefaultRequestHeaders.Remove("Origin");
        api.Http.DefaultRequestHeaders.Host = "untrusted.invalid";
        await api.Send(HttpMethod.Get, "workspace/checkpoints/status", expected: HttpStatusCode.Forbidden);
        api.Http.DefaultRequestHeaders.Host = null;
        await api.Send(HttpMethod.Get, "agents/default/cron/jobs?agent_id=other", expected: HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Get, "agents/default/cron/jobs", expected: HttpStatusCode.BadRequest, agent: "other");
        await api.Send(HttpMethod.Get, "config/scroll?agent_id=default&agent_id=other", expected: HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Get, "agents/missing/workspace/checkpoints/status", expected: HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Get, "agents/default/config/scroll?agent_id=default", agent: "default");
        Assert.False(api.Host.Advice("default").Enabled);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task UnknownDuplicateAndOversizedFieldsFailBeforeMutation()
    {
        await using var api = await DesktopServer.Open();
        await api.Send(HttpMethod.Put, "config/scroll", """{"enabled":true,"enabled":false}""", HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, "config/scroll", new { agent_id = "other", enabled = false }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, "config/scroll", new string('a', 262145), HttpStatusCode.RequestEntityTooLarge);
        using var plain = new StringContent("malformed");
        using var response = await api.Http.PutAsync("config/scroll", plain, DesktopServer.Stop);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Null(api.Host.Store.Setting("scroll-options:default"));
    }

    [Fact]
    public async Task LimitedApiDoesNotRegisterOwnerControls()
    {
        await using var api = await DesktopServer.Open(limited: true);
        foreach (var path in new[]
        {
            "agents/default/cron/jobs", "config/heartbeat", "config/scroll", "workspace/checkpoints/status",
            "advisor-mode", $"chats/{api.Chat.Id}/proactive", $"chats/{api.Chat.Id}/loops"
        })
            await api.Send(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        Assert.Equal("ok", (await api.Get("health")).GetProperty("status").GetString());
        Assert.Empty(api.Model.Requests);
    }
}
