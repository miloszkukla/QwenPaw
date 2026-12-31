using System.Net;
using QwenPaw.Core;

namespace QwenPaw.PowerContext.Tests;

public sealed class TransportTests
{
    private const string Secret = "synthetic-only-bearer";
    private static PowerContextOptions Enabled => Profile.Options with { AutoRecall = true, AutoPersist = true };
    private static ToolCall Call => new("id", "memory_search", """{"query":"synthetic"}""");

    public static IEnumerable<object[]> BadPayloads()
    {
        string hit = TestServer.Hit();
        foreach (var item in new[]
        {
            "{}", "[]", "no json", "{\"hits\":1}", "{\"hits\":[],\"hits\":[]}",
            TestServer.Hits("null"), TestServer.Hits("false"), TestServer.Hits("{}"),
            TestServer.Hits(hit, hit, hit, hit, hit, hit),
            TestServer.Hits(TestServer.Hit("\u001b[0m")),
            TestServer.Hits(TestServer.Hit(Secret)), TestServer.Hits(TestServer.Hit(score: 1.01)),
            TestServer.Hits(TestServer.Hit(score: -.1)),
            TestServer.Hits(hit.Replace("0.9", "1e1000")),
            TestServer.Hits(hit.Replace("0.9", "true")),
            TestServer.Hits(hit.Replace("0.9", "null")),
            TestServer.Hits(hit.Replace("0.9", "\"0.9\"")),
            TestServer.Hits(hit.Replace("\"prior decision\"", "null")),
            TestServer.Hits(hit.Replace("\"text\"", "\"bogus\":\"field\",\"text\"")),
            TestServer.Hits(hit.Replace("\"revision\":2", "\"revision\":0")),
            TestServer.Hits(hit.Replace("\"revision\":2", "\"revision\":1.2")),
            TestServer.Hits(hit.Replace("\"revision\":2", "\"revision\":true")),
            TestServer.Hits(hit.Replace("\"revision\":2", "\"revision\":2,\"other\":0")),
            TestServer.Hits(hit.Replace("\"entry_id\"", "\"extra\":0,\"entry_id\"")),
            TestServer.Hits(hit.Replace("version-1", "")),
            TestServer.Hits(hit.Replace("entry-1", "line\\nfeed")),
            TestServer.Hits(hit.Replace("entry-1", new string('a', 129))),
            TestServer.Hits(hit.Replace("entry-1", Secret)),
            TestServer.Hits(hit.Replace("entry-1", "有")),
            TestServer.Hits(hit.Replace("artifact-8", "has spaces")),
            TestServer.Hits(hit.Replace("fts", "unsupported")),
            TestServer.Hits(hit.Replace("\"fts\"", "null")),
            TestServer.Hits(hit.Replace("matched_by", "unknown"))
        }) yield return [item];
    }

    [Theory]
    [MemberData(nameof(BadPayloads))]
    public async Task InvalidOrCredentialBearingHitsCannotReachModel(string payload)
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled, Secret);
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json(payload));
        Assert.Empty(await service.RecallAsync("synthetic", Profile.Token));
        Assert.NotNull(service.LastError);
        Assert.DoesNotContain(Secret, service.LastError);
        var result = await service.Tools[0].Execute(Call, Profile.Token);
        Assert.True(result.IsError);
        Assert.DoesNotContain(Secret, result.Text);
        Assert.DoesNotContain("prior decision", result.Text);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task ErrorBodyAndHeadersStayPrivateAndRequestsAreNotRetried(int status)
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled, Secret);
        profile.Server.Respond = (_, _) =>
        {
            var response = TestServer.Json("private contents " + Secret, (HttpStatusCode)status);
            response.Headers.Location = new Uri("https://redirect.invalid/" + Secret);
            response.ReasonPhrase = Secret;
            return Task.FromResult(response);
        };
        Assert.False(await service.PersistAsync([new(Role.User, "goal")], Profile.Token));
        Assert.Equal($"PowerContext remember failed with HTTP {status}.", service.LastError);
        var result = await service.Tools[0].Execute(Call, Profile.Token);
        Assert.True(result.IsError);
        Assert.Equal($"PowerContext search failed with HTTP {status}.", result.Text);
        Assert.Equal(2, profile.Server.Requests.Count);
        Assert.All(profile.Server.Requests, r => Assert.Equal("pc.invalid", r.Uri.Host));
    }

    [Fact]
    public async Task ATokenPastedIntoVisibleTextIsNeverSentForStorageOrSearch()
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled, Secret);
        Assert.Empty(await service.RecallAsync("token " + Secret, Profile.Token));
        Assert.False(await service.PersistAsync([new(Role.User, "token " + Secret)], Profile.Token));
        Assert.NotNull(service.LastError);
        Assert.DoesNotContain(Secret, service.LastError);
        Assert.Empty(profile.Server.Requests);
    }

    [Fact]
    public async Task TransportExceptionsAndInvalidWriteResponsesAreSafe()
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled, Secret);
        profile.Server.Respond = (_, _) => throw new HttpRequestException(Secret);
        var result = await service.Tools[0].Execute(Call, Profile.Token);
        Assert.True(result.IsError);
        Assert.Equal("PowerContext search failed.", result.Text);
        Assert.False(await service.PersistAsync([new(Role.User, "goal")], Profile.Token));
        Assert.Equal("PowerContext remember failed.", service.LastError);
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json("[]"));
        Assert.False(await service.PersistAsync([new(Role.User, "goal")], Profile.Token));
        Assert.Equal("PowerContext remember returned an invalid response.", service.LastError);
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json("{}"));
        Assert.True(await service.PersistAsync([new(Role.User, "goal")], Profile.Token));
        Assert.Null(service.LastError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnforcesLimitBeforeParsingBodiesEvenWithoutContentLength(bool declare)
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled);
        profile.Server.Respond = (_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new Body(async (stream, ct) =>
            {
                byte[] spaces = new byte[65536];
                Array.Fill(spaces, (byte)' ');
                for (int i = 0; i < 64; i++) await stream.WriteAsync(spaces, ct);
                await stream.WriteAsync("{}"u8.ToArray(), ct);
            }, declare ? 4194306 : null)
        });
        Assert.False(await service.PersistAsync([new(Role.User, "goal")], Profile.Token));
        Assert.NotNull(service.LastError);
    }

    [Fact]
    public async Task PreCanceledRequestsSkipAllTransport()
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled);
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RecallAsync("query", source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PersistAsync([new(Role.User, "goal")], source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.Tools[0].Execute(Call, source.Token));
        Assert.Empty(profile.Server.Requests);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CancellationOrDisposalStopsHeadersAndStreamingBody(bool headers, bool dispose)
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Blocked(CancellationToken token)
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        profile.Server.Respond = async (_, token) =>
        {
            if (headers) await Blocked(token);
            return new HttpResponseMessage { Content = new Body((_, ct) => Blocked(ct)) };
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Profile.Token);
        var pending = service.PersistAsync([new(Role.User, "goal")], stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Profile.Token);
        if (dispose) service.Dispose();
        else stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Profile.Token));
        Assert.Null(service.LastError);
        Assert.Single(profile.Server.Requests);
    }

    [Fact]
    public async Task TimeoutIncludesStreamingBodyAndDoesNotMasqueradeAsUserCancellation()
    {
        using var profile = new Profile();
        using var service = profile.Create(Enabled with { Timeout = 1 });
        profile.Server.Respond = (_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new Body((_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct))
        });
        Assert.Empty(await service.RecallAsync("query", Profile.Token).WaitAsync(TimeSpan.FromSeconds(5), Profile.Token));
        Assert.Equal("PowerContext search timed out.", service.LastError);
    }

    private sealed class Body(Func<Stream, CancellationToken, Task> write, long? size = null) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Expected a cancellation token.");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            write(stream, token);

        protected override bool TryComputeLength(out long length)
        {
            length = size ?? 0;
            return size.HasValue;
        }
    }
}
