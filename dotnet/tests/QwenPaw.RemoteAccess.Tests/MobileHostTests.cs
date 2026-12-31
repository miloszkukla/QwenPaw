using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Web;
using QRCoder;
using QwenPaw.Core;
using QwenPaw.Host;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class MobileHostTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MobileAccess Open(PawHost host, SyntheticPlatform fixture) =>
        new(host, "owner", SyntheticPlatform.Origin, SyntheticPlatform.Relay, fixture.Open(), fixture.Clock);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserRedirectPhoneConfirmationAndExplicitRevocation(bool approve)
    {
        using var root = new TemporaryRoot();
        await using var host = new PawHost(root.Path);
        using var platform = new SyntheticPlatform { ExchangeOnApproval = true };
        await using var mobile = Open(host, platform);
        Assert.Empty(platform.Calls);
        Assert.Throws<InvalidOperationException>(() => mobile.CreateChat("default", "codex"));
        using var local = new HttpClient(new HttpClientHandler { UseProxy = false });
        var registered = await mobile.EnrollAsync("local", async (login, stop) =>
        {
            var fields = HttpUtility.ParseQueryString(login.Query);
            platform.ExpectedChallenge = fields["code_challenge"];
            platform.RedirectUri = fields["redirect_uri"];
            using var response = await local.GetAsync(platform.RedirectUri + "?code=code&state=" + fields["state"], stop);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }, Token);
        Assert.True(registered.Enrolled);
        Assert.True(registered.SignedIn);
        Assert.Equal(0, platform.Connections);
        Assert.Equal(approve, await mobile.SignInPhoneAsync((link, _) =>
        {
            Assert.Equal("#ticket=" + platform.MobileTicket, link.Url.Fragment);
            byte[] png = PngByteQRCodeHelper.GetQRCode(link.Url.AbsoluteUri, QRCodeGenerator.ECCLevel.M, 6);
            Assert.True(png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
            Assert.DoesNotContain(platform.MobileTicket, JsonSerializer.Serialize(link));
            return Task.FromResult(true);
        }, (status, _) =>
        {
            Assert.Equal("123456", status.VerificationCode);
            return Task.FromResult(approve);
        }, Token));
        Assert.Equal(approve ? 1 : 0, platform.Approvals);
        Assert.True(await mobile.RevokeAsync(Token));
        Assert.False(File.Exists(platform.FilePath));
    }

    [Fact]
    public async Task SelectedConversationStreamsThroughTheOutboundRelay()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var stop = deadline.Token;
        using var root = new TemporaryRoot();
        using var platform = new SyntheticPlatform();
        await using var peer = platform.Peer = new RelayPeer();
        bool useCodex = Environment.GetEnvironmentVariable("QWENPAW_TEST_MOBILE_CODEX") == "1";
        string answer = "SAGE-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var host = new PawHost(root.Path, useCodex ? null : new Echo(answer));
        await using var mobile = Open(host, platform);
        await platform.EnrollAsync(mobile.Client, stop);
        var desktop = host.CreateChat("default", "Private desktop", "codex");
        var chat = mobile.CreateChat("default", "codex", "Phone");
        host.Store.Append(desktop.Id, new(Role.User, "PRIVATE-OFFLINE-DATA"));
        Assert.Equal(chat.Id, Assert.Single(mobile.Chats("default")).Id);
        Assert.Throws<ArgumentException>(() => { _ = mobile.ConnectAsync("default", desktop.Id, stop); });
        string? started = null;
        host.MobileTurnStarted += id => started = id;
        var connection = mobile.ConnectAsync("default", chat.Id, stop);
        await peer.ExpectAsync("hello").WaitAsync(stop);
        Assert.True(mobile.Client.Status.IsRunning);

        void Request(string stream, object message)
        {
            peer.Open(stream);
            peer.Push("data", stream, JsonSerializer.SerializeToUtf8Bytes(message));
            peer.Push("end", stream);
        }

        Request("reject", new { method = "GET", path = "/chats/" + desktop.Id });
        await peer.ErrorAsync("reject", "UNSUPPORTED_OPERATION").WaitAsync(stop);
        Request("chats", new { method = "GET", path = "/chats" });
        await peer.ExpectAsync("result_meta", "chats").WaitAsync(stop);
        var chats = Encoding.UTF8.GetString((await peer.ExpectAsync("data", "chats").WaitAsync(stop)).Payload);
        Assert.Contains(chat.Id, chats);
        Assert.DoesNotContain(desktop.Id, chats);
        await peer.ExpectAsync("end", "chats").WaitAsync(stop);

        var input = JsonSerializer.SerializeToUtf8Bytes(new { expected_chat_id = chat.Id,
            input = "Reply with exactly this code and no other text: " + answer });
        Request("send", new { method = "POST", path = "/console/chat", body = Convert.ToBase64String(input) });
        var meta = await peer.ExpectAsync("result_meta", "send").WaitAsync(stop);
        Assert.Equal(200, meta.Metadata.GetProperty("status").GetInt32());
        string? id = meta.Metadata.GetProperty("headers").GetProperty("x-qwenpaw-run-id").GetString();
        Assert.Equal(chat.Id, started);
        using var output = new MemoryStream();
        while (true)
        {
            var part = await peer.NextAsync().AsTask().WaitAsync(stop);
            if (part.Type == "hello") continue;
            Assert.Equal("send", part.Stream);
            if (part.Type == "end") break;
            Assert.Equal("data", part.Type);
            output.Write(part.Payload);
            peer.Push("window_update", "send");
        }
        var events = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("PRIVATE-OFFLINE-DATA", events);
        Assert.DoesNotContain("headline", events);
        Assert.Contains(answer, events);
        Assert.Contains("completed", events);
        var saved = host.Store.History(chat.Id);
        Assert.Equal(answer, QwenPaw.Scroll.EvictionIndex.VisibleText(saved.Last()).Trim());
        Assert.Equal(id, Assert.Single(host.Store.Runs(chat.Id)).Id);
        Assert.Equal(2, saved.Count);
        await mobile.StopAsync();
        await connection.WaitAsync(stop);
        Assert.Null(mobile.Shared);
        Assert.False(mobile.Client.Status.IsRunning);
        Assert.True(mobile.Client.Status.Enrolled);
        Assert.Equal(1, platform.Connections);
    }

    private sealed class TemporaryRoot : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-mobile-host-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(true);
    }

    private sealed class Echo(string answer) : IAgentLoop
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Assert.Empty(request.Tools);
            Assert.Null(request.Fallback);
            Assert.DoesNotContain(request.History, m => m.Text.Contains("PRIVATE-OFFLINE-DATA"));
            yield return new(TurnEventKind.Text, answer[..3]);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, answer + "\n⟦ headline ⟧"));
        }
    }
}
