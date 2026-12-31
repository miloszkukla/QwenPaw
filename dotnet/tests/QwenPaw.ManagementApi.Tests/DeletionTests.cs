using System.Net;

namespace QwenPaw.ManagementApi.Tests;

public sealed class DeletionTests
{
    [Fact]
    public async Task OwnerDeletionRunsHostCleanupOnlyAfterScopeAndIdleChecks()
    {
        await using var api = await DesktopServer.Open();
        api.Host.Proactive.Configure("default", api.Chat.Id, true);
        api.Host.Proactive.Configure("other", api.Other.Id, true);
        api.Host.Browser.Enable("other", new(AllowedOrigins: ["https://example.org"]));
        string chatPath = "agents/default/chats/" + api.Chat.Id;
        using (api.Host.Runtime.ReserveIdle(api.Chat.Id))
            await api.Send(HttpMethod.Delete, chatPath, expected: HttpStatusCode.Conflict);
        Assert.True(api.Host.Proactive.Status("default", api.Chat.Id).Enabled);
        await api.Send(HttpMethod.Delete, chatPath);
        Assert.Null(api.Host.Store.GetChat(api.Chat.Id));
        Assert.Equal(0, api.Host.Proactive.Clear("default", api.Chat.Id));
        Assert.True(api.Host.Proactive.Status("other", api.Other.Id).Enabled);
        await api.Send(HttpMethod.Delete, "agents/other");
        Assert.Null(api.Host.Store.GetChat(api.Other.Id));
        Assert.False(api.Host.Browser.IsEnabled("other"));
        Assert.Equal(0, api.Host.Proactive.Clear("other"));
    }
}
