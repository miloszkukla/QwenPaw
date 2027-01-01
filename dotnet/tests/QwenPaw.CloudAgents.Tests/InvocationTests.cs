using System.Net;
using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.CloudAgents.Tests.CloudFixture;

namespace QwenPaw.CloudAgents.Tests;

public sealed class InvocationTests
{
    [Fact]
    public async Task GatewaySendsTheApprovedMessageOnlyToThePinnedRpcPath()
    {
        const string text = "  编写 \"report\"\n\tshow €5 and 🌍";
        using var f = new CloudFixture();
        var result = await f.Client.InvokeAsync(Chat, new(Alias, text), (approval, token) =>
        {
            Assert.Empty(f.Public.Requests);
            Assert.Empty(f.Private.Requests);
            Assert.Empty(f.Reads);
            return f.Approve(approval, token);
        });
        var approved = Assert.Single(f.Approvals);
        Assert.Equal(new CloudApproval("main", Chat.Id, Alias, Url + "/rpc", CloudAuth.Gateway, text, null, true), approved);
        Assert.DoesNotContain(text, approved.ToString());
        Assert.DoesNotContain(text, new CloudRequest(Alias, text).ToString());
        var posted = Assert.Single(f.Private.Requests);
        Assert.Equal(HttpMethod.Post, posted.Method);
        Assert.Equal("1.0.0", posted.Version);
        Assert.Equal(approved.RpcUrl, posted.Url);
        Assert.Equal("Bearer " + Key, posted.Authorization);
        Assert.Equal("application/json", posted.ContentType);
        Assert.Contains("text/event-stream", posted.Accept);
        Assert.DoesNotContain(Key, posted.Body!);
        Assert.DoesNotContain(KeyName, posted.Body!);
        var body = JsonElement.Parse(posted.Body!);
        Assert.Equal("2.0", body.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, body.GetProperty("id").GetInt32());
        Assert.Equal("SendStreamingMessage", body.GetProperty("method").GetString());
        var message = body.GetProperty("params").GetProperty("message");
        Assert.True(Guid.TryParseExact(message.GetProperty("messageId").GetString(), "D", out _));
        Assert.Equal("ROLE_USER", message.GetProperty("role").GetString());
        Assert.False(message.TryGetProperty("contextId", out _));
        Assert.Equal(text, Assert.Single(message.GetProperty("parts").EnumerateArray()).GetProperty("text").GetString());
        Assert.Equal(new CloudResult("hello", "", "", "", 1), result);
        Assert.Equal(KeyName, Assert.Single(f.Reads));
    }

    [Theory]
    [InlineData(CloudAuth.None)]
    [InlineData(CloudAuth.Bearer)]
    [InlineData(CloudAuth.ApiKey)]
    public async Task NonGatewayAgentsUseTheExactConfiguredUriAndPerRequestCredentials(CloudAuth auth)
    {
        string? key = auth == CloudAuth.None ? null : "SECOND_KEY";
        using var f = new CloudFixture(Gateway, new("second", Other, auth, key, Streaming: false));
        f.Credential = name => name == KeyName ? Key : "abc123-xyz";
        f.Private.Reply = (_, _) => Ready(Rpc(Message("ok")));
        await f.Invoke();
        await f.Invoke(alias: "second");
        var calls = f.Private.Requests.ToArray();
        Assert.Equal("Bearer " + Key, calls[0].Authorization);
        Assert.Equal(Other, calls[1].Url);
        Assert.Equal(auth == CloudAuth.None ? null : "Bearer abc123-xyz", calls[1].Authorization);
        Assert.DoesNotContain("text/event-stream", calls[1].Accept);
        Assert.Equal("SendMessage", JsonElement.Parse(calls[1].Body!).GetProperty("method").GetString());
        Assert.Equal(auth == CloudAuth.None ? [KeyName] : new[] { KeyName, key! }, f.Reads.ToArray());
        Assert.All(f.Public.Requests, r => Assert.Null(r.Authorization));
        Assert.All(f.Private.Requests, r => Assert.DoesNotContain(Key, r.Body!));
    }

    [Fact]
    public async Task EveryRequestRequiresNewOwnerApprovalBeforeAnyNetworkOrKeyLookup()
    {
        using var f = new CloudFixture();
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.InvokeAsync(Chat, new(Alias, "query"),
            (_, _) => Task.FromResult(false)));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.InvokeAsync(Chat, new(Alias, "query"),
            (_, _) => throw new Exception(Key)));
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
        await f.Invoke();
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Client.InvokeAsync(Chat, new(Alias, "plan"),
            (_, _) => Task.FromResult(false)));
        Assert.Single(f.Private.Requests);
        Assert.Single(f.Reads);
    }

    [Fact]
    public async Task ContextScopeCoversAliasAndLocalChatStorageSessionAndCredential()
    {
        using var f = new CloudFixture(Gateway, new("second", Other));
        f.Private.Reply = (_, _) => Ready(Message("ok", "C.se-ss:01"));
        var result = await f.Invoke();
        var context = result.ContextId;
        Assert.Equal("C.se-ss:01", context);
        await f.Invoke("continue", context: context);
        Assert.Equal(context, f.Approvals.Last().ContextId);
        Assert.Equal(context, JsonElement.Parse(f.Private.Requests.Last().Body!).GetProperty("params")
            .GetProperty("message").GetProperty("contextId").GetString());
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(context: "guess"));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(alias: "second", context: context));
        foreach (var chat in new[] { Chat with { Id = "other" }, Chat with { StorageId = "other" },
                     Chat with { SessionId = "other" } })
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(chat: chat, context: context));
        Assert.Equal(2, f.Approvals.Count);
        f.Credential = _ => "another-fixture-secret";
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(context: context));
        Assert.Equal(3, f.Approvals.Count);
        Assert.Equal(2, f.Private.Requests.Count);
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(chat: ChatSpec.Create("main")));
        using var fresh = new CloudFixture();
        await Assert.ThrowsAsync<CloudAgentException>(() => fresh.Invoke(context: context));
        Assert.Empty(fresh.Public.Requests);
    }

    [Fact]
    public async Task ServerCannotReplaceThePreviouslyApprovedContext()
    {
        using var f = new CloudFixture();
        f.Private.Reply = (_, _) => Ready(Message("ok", "id1"));
        await f.Invoke();
        f.Private.Reply = (_, _) => Ready(Message("ok", "id2"));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(context: "id1"));
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(context: "id2"));
        Assert.Equal(2, f.Private.Requests.Count);
    }

    [Fact]
    public async Task RejectsInvalidPayloadOrChatBeforeAnyReviewOrSideEffect()
    {
        using var f = new CloudFixture();
        foreach (string text in new[] { "", " \r\n ", "a\u0000b", "a\u001bb", "a\u202eb", "a\u2067b",
                     new string('x', 32769), "a\ud800b" })
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(text));
        foreach (var chat in new[] { Chat with { Archived = true }, Chat with { AgentId = "other" },
                     Chat with { UserId = "remote" }, Chat with { Channel = "slack" }, Chat with { Source = "job" },
                     Chat with { StorageId = "" }, Chat with { Id = "" }, Chat with { SessionId = "" } })
        {
            Assert.Empty(f.Client.BindTools(chat));
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(chat: chat));
        }
        foreach (var alias in new[] { "red", "BLUE", Url, "" })
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(alias: alias));
        Assert.Empty(f.Approvals);
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task MalformedAndMissingCredentialsAreNeverSentOrDisclosed()
    {
        using var f = new CloudFixture();
        foreach (string? secret in new[] { null, "", " ", "token\t", "token\r\nHeader: value", "token?", new string('x', 8193) })
        {
            f.Credential = _ => secret;
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        }
        f.Credential = _ => throw new ArgumentException(Key);
        var failure = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.DoesNotContain(Key, failure.ToString());
        Assert.Null(failure.InnerException);
        f.Credential = _ => Key;
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke("Please echo " + Key));
        Assert.Empty(f.Private.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task NeverRetriesCallsFollowsRedirectsOrLeaksHttpErrors(HttpStatusCode code)
    {
        using var f = new CloudFixture();
        f.Private.Reply = (_, _) =>
        {
            var response = new HttpResponseMessage(code) { Content = new StringContent(Key), ReasonPhrase = Key };
            response.Headers.Location = new Uri(Other);
            return Task.FromResult(response);
        };
        var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.Contains(((int)code).ToString(), error.Message);
        Assert.DoesNotContain(Key, error.ToString());
        Assert.DoesNotContain(Other, error.ToString());
        Assert.Single(f.Private.Requests);
    }

    [Fact]
    public async Task RefusesUnexpectedEncodingFinalUriAndLeakyTransportExceptions()
    {
        using var f = new CloudFixture();
        f.Private.Reply = (_, _) =>
        {
            var response = Json(Message("not expected"));
            response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        };
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Private.Reply = (_, _) =>
        {
            var response = Json(Message("not expected"));
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Post, Other);
            return Task.FromResult(response);
        };
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        f.Private.Reply = (_, _) => throw new HttpRequestException(Key);
        var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.DoesNotContain(Key, error.ToString());
        Assert.Null(error.InnerException);
        Assert.Empty(f.Updates);
    }
}