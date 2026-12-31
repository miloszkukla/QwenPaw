using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Channels;
using static QwenPaw.Telephony.Tests.AzureBotFixture;

namespace QwenPaw.Telephony.Tests;

public sealed class AzureBotChannelTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SignatureAudienceIssuerAndLifetimeAreCheckedBeforeReadingTheBody()
    {
        using var f = new AzureBotFixture();
        string jwt = f.Sign();
        int signature = jwt.LastIndexOf('.') + 1;
        string forged = jwt[..signature] + (jwt[signature] == 'A' ? 'B' : 'A') + jwt[(signature + 1)..];
        foreach (string invalid in new[]
        {
            "", "not-a-token", forged, f.Sign(algorithm: "HS256"), f.Sign(kid: "missing"),
            f.Sign(c => c["aud"] = "elsewhere"), f.Sign(c => c["aud"] = new[] { c["aud"] }),
            f.Sign(c => c["iss"] = Issuer + "/suffix"),
            f.Sign(c => c["iss"] = "https://example.test/d6d49420-f39b-4df7-a1dc-d59a935871db/"),
            f.Sign(c => c.Remove("exp")), f.Sign(c => c.Remove("nbf")),
            f.Sign(c => c["nbf"] = f.Now + 301), f.Sign(c => c["iat"] = f.Now + 301),
            f.Sign(c => { c["nbf"] = f.Now - 600; c["exp"] = f.Now - 300; })
        })
        {
            Assert.Equal(401, await f.PostAsync(invalid, Encoding.UTF8.GetBytes("not JSON")));
            Assert.Equal(0, f.BodyRead);
        }
        Assert.Empty(f.Received);
        Assert.Equal(1, f.MetadataRequests);
        Assert.Equal(1, f.KeyRequests);
        Assert.Equal(400, await f.PostAsync(jwt, Encoding.UTF8.GetBytes("not JSON")));
        Assert.Equal(400, await f.PostAsync(jwt, new[] { "wrong" }));
        Assert.Equal(404, await f.PostAsync(jwt, path: "/messages"));
        Assert.Equal(405, await f.PostAsync(jwt, method: "GET"));
        Assert.Equal(0, f.BodyRead);
    }

    [Fact]
    public async Task OnlyPinnedMetadataKeysAreAcceptedAndUnknownKidsHaveARefreshCooldown()
    {
        using var f = new AzureBotFixture();
        foreach (string url in new[] { "http://login.botframework.com/v1/keys", "https://login.botframework.com.test/keys",
            "https://user@login.botframework.com/keys", "https://login.botframework.com:8443/keys" })
        {
            f.MetadataKeys = url;
            Assert.Equal(401, await f.PostAsync(f.Sign()));
            Assert.Equal(0, f.KeyRequests);
        }
        f.MetadataKeys = KeysUrl;
        Assert.Equal(200, await f.PostAsync(f.Sign()));
        f.KeyId = "rotated";
        Assert.Equal(401, await f.PostAsync(f.Sign()));
        Assert.Equal(1, f.KeyRequests);
        f.Advance(61);
        Assert.Equal(200, await f.PostAsync(f.Sign()));
        Assert.Equal(2, f.KeyRequests);
        f.Advance(3601);
        Assert.Equal(200, await f.PostAsync(f.Sign()));
        Assert.Equal(3, f.KeyRequests);
    }

    [Fact]
    public async Task SignedServiceUrlAndChannelEndorsementMustMatchExactly()
    {
        using var f = new AzureBotFixture { Endorsements = ["msteams"] };
        string jwt = f.Sign();
        Assert.Equal(403, await f.PostAsync(jwt, Activity(channel: "slack")));
        Assert.Equal(403, await f.PostAsync(jwt, Activity(service: Service + "changed")));
        Assert.Equal(403, await f.PostAsync(f.Sign(c => c.Remove("serviceurl"))));
        Assert.Equal(403, await f.PostAsync(f.Sign(c => c["serviceUrl"] = Service + "other")));
        foreach (string url in new[] { "http://connector.test", "https://user@connector.test",
            "https://connector.test?x=1", "https://connector.test/#fragment", "https://127.0.0.1/" })
            Assert.Equal(403, await f.PostAsync(f.Sign(c => c["serviceurl"] = url), Activity(service: url)));
        Assert.Empty(f.Received);
        Assert.Equal(0, f.TokenRequests);
        Assert.Equal(200, await f.PostAsync(f.Sign(c => { c.Remove("serviceurl"); c["serviceUrl"] = Service; })));
        Assert.Single(f.Received);
    }

    [Fact]
    public async Task NativeMentionsAndExactIdsGateMessagesWhileInvokeOnlyAcknowledges()
    {
        using var f = new AzureBotFixture();
        string jwt = f.Sign();
        Assert.Equal(200, await f.PostAsync(jwt, Activity(aad: "AAD-user")));
        Assert.Equal(200, await f.PostAsync(jwt, new
        {
            type = "message", channelId = "msteams", serviceUrl = Service, text = "malformed identity",
            from = new { id = "fallback", aadObjectId = 12 }, conversation = new { id = "room/A" }
        }));
        Assert.Equal(200, await f.PostAsync(jwt, Activity(room: "room/a")));
        Assert.Equal(200, await f.PostAsync(jwt, Activity(group: true)));
        Assert.Equal(200, await f.PostAsync(jwt, Activity(group: true, mention: "other")));
        Assert.Equal(200, await f.PostAsync(jwt, Activity(type: "invoke")));
        using var result = JsonDocument.Parse(f.ResponseBody);
        Assert.Equal(200, result.RootElement.GetProperty("status").GetInt32());
        Assert.Empty(f.Received);
        Assert.Equal(200, await f.PostAsync(jwt, Activity(group: true, mention: "bot-A")));
        var message = Assert.Single(f.Received);
        Assert.True(message.IsGroup);
        Assert.Equal("azure_bot", message.Channel);
        Assert.Equal("msteams:room/A:activity-A", message.EventId);
        Assert.Equal("aad-user", message.SenderId);
        Assert.Equal("azure_bot:msteams:room/A", message.SessionId);
        Assert.Equal("msteams:room/A", message.Target.ConversationId);
        Assert.Equal("hello", message.Text);
        Assert.Equal(200, await f.PostAsync(jwt, Activity(aad: null, id: "next")));
        Assert.Equal("fallback", f.Received[^1].SenderId);
        Assert.False(f.Received[^1].IsGroup);
    }

    [Fact]
    public async Task SameConversationRetainsIndependentReplyRecipientsAndPrivateHandles()
    {
        using var f = new AzureBotFixture();
        const string alternate = "https://another.test/path";
        string aad = f.Sign(c => c["iss"] = "https://sts.windows.net/d6d49420-f39b-4df7-a1dc-d59a935871db/");
        string v2 = f.Sign(c =>
        {
            c["iss"] = "https://login.microsoftonline.com/d6d49420-f39b-4df7-a1dc-d59a935871db/v2.0";
            c["serviceurl"] = alternate;
        });
        Assert.Equal(200, await f.PostAsync(aad));
        Assert.Equal(200, await f.PostAsync(v2, Activity(service: alternate, bot: "bot-B", id: "next")));
        ChannelTarget a = f.Received[0].Target, b = f.Received[1].Target;
        Assert.NotEqual(a.ThreadId, b.ThreadId);
        foreach (var target in new[] { new ChannelTarget(a.ConversationId), a with { ThreadId = "unknown" },
            a with { ConversationId = "slack:room/A" }, a with { ConversationId = "unknown" } })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Bot.SendAsync(target, "blocked", Token));
        Assert.Equal(0, f.TokenRequests);

        Assert.Equal("reply-1", Assert.Single(await f.Bot.SendAsync(b, "second", Token)));
        Assert.Equal("reply-2", Assert.Single(await f.Bot.SendAsync(a, "first", Token)));
        Assert.Equal(1, f.TokenRequests);
        Assert.Equal(1, f.KeyRequests);
        Assert.Equal(1, f.MetadataRequests);
        Assert.Collection(f.Replies,
            item => Check(item, alternate + "/", "bot-B", "second"),
            item => Check(item, Service, "bot-A", "first"));
        static void Check((Uri Url, JsonElement Body) item, string service, string bot, string text)
        {
            Assert.Equal(service + "v3/conversations/room%2FA/activities", item.Url.AbsoluteUri);
            Assert.Equal("message", item.Body.GetProperty("type").GetString());
            Assert.Equal(bot, item.Body.GetProperty("from").GetProperty("id").GetString());
            Assert.Equal(text, item.Body.GetProperty("text").GetString());
        }

        f.Advance(3541);
        await f.Bot.SendAsync(a, "refresh", Token);
        Assert.Equal(2, f.TokenRequests);
        f.Bot.Dispose();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Bot.SendAsync(a, "stale", Token));
    }

    [Fact]
    public async Task InlineRepliesWorkFailedCallbacksRevokeTheirRoutesAndRedirectsNeverReplay()
    {
        using var f = new AzureBotFixture("tenant.test");
        f.Callback = (message, ct) => f.Bot.SendAsync(message.Target, "inline", ct);
        Assert.Equal(200, await f.PostAsync(f.Sign()));
        Assert.Single(f.Replies);
        f.Callback = (_, _) => throw new InvalidOperationException("handler");
        Assert.Equal(503, await f.PostAsync(f.Sign(), Activity(id: "failed")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Bot.SendAsync(f.Received[^1].Target, "stale", Token));
        f.ReplyStatus = HttpStatusCode.Redirect;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            f.Bot.SendAsync(f.Received[0].Target, "no replay", Token));
        Assert.Equal(HttpStatusCode.Redirect, error.StatusCode);
        Assert.Equal(2, f.Replies.Count);
        Assert.Equal(1, f.TokenRequests);
    }

    [Fact]
    public void TenantCannotOverrideAuthorityOrInjectOAuthPath()
    {
        foreach (string value in new[] { "../other", "x/y", "x?y", "@evil.test", "x%2Fy", "x#y", "." })
            Assert.Throws<ArgumentException>(() => new AzureBotChannel(new([], []), tenantId: value));
        Assert.Throws<InvalidOperationException>(() => new AzureBotChannel(new([], []),
            appIdVariable: Guid.NewGuid().ToString("N"), appPasswordVariable: Guid.NewGuid().ToString("N")));
    }
}
