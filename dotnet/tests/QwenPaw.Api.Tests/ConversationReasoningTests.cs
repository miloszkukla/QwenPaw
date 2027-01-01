using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Api.Tests;

public sealed class ConversationReasoningTests
{
    [Fact]
    public async Task OwnerReadsAndWritesExactModelEffortWithoutChangingProviderOrCallingIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var id = (await host.Post("chats", new { name = "Review", user_id = "local" })).GetProperty("id").GetString()!;
        string path = $"chats/{id}/reasoning";
        var before = await host.Get(path);
        Assert.Equal("test", before.GetProperty("provider_id").GetString());
        Assert.Equal("tiny", before.GetProperty("model").GetString());
        Assert.Contains(before.GetProperty("options").EnumerateArray(), choice => choice.GetString() == "high");
        Assert.DoesNotContain("hidden", before.GetRawText());
        Assert.DoesNotContain("PRIVATE_KEY_NAME", before.GetRawText());
        var command = new { provider_id = "test", model = "tiny", effort = "high" };
        using (host.Runtime.ReserveIdle(id))
        using (var busy = await host.Http.PutAsJsonAsync(path, command, token))
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        using (var response = await host.Http.PutAsJsonAsync(path, command, token))
            response.EnsureSuccessStatusCode();
        Assert.Equal("high", (await host.Get(path)).GetProperty("effective_effort").GetString());
        Assert.Null(host.Store.GetChat(id)!.ProviderId);
        using (var cross = await host.Http.GetAsync(path + "?agent_id=other", token))
            Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        foreach (var invalid in new[]
        {
            """{"provider_id":"test","model":"tiny"}""",
            """{"provider_id":"test","model":"other","effort":"high"}""",
            """{"provider_id":"test","model":"tiny","effort":"high","unexpected":true}""",
            """{"provider_id":"test","model":"tiny","effort":"high","effort":null}""",
            """{"provider_id":"test","model":"tiny","effort":"unsupported"}"""
        })
        {
            using var content = new StringContent(invalid, Encoding.UTF8, "application/json");
            using var response = await host.Http.PutAsync(path, content, token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal("high", ChatReasoning.Preference(host.Store.GetChat(id)!, Assert.Single(host.Store.Providers())));
        using (var reset = await host.Http.PutAsJsonAsync(path, new { provider_id = "test", model = "tiny", effort = (string?)null }, token))
            reset.EnsureSuccessStatusCode();
        Assert.Null(host.Store.GetChat(id)!.ReasoningPreferences);
        Assert.Empty(host.Store.History(id));
        Assert.Empty(host.Store.Runs());
    }
}
