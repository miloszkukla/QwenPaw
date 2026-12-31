using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static QwenPaw.Chrome.Tests.ChromeFixture;

namespace QwenPaw.Chrome.Tests;

public sealed class BoundaryTests
{
    [Theory]
    [InlineData("")]
    [InlineData("http://docs.example.org")]
    [InlineData("file:///work/preview")]
    [InlineData("chrome://extensions")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://local.lan")]
    [InlineData("https://private.internal")]
    [InlineData("https://*.example.org")]
    [InlineData("https://foo.example.org:443")]
    [InlineData("https://foo.example.org:9443")]
    [InlineData("https://host.example.org.")]
    [InlineData("https://host.example.org/path")]
    [InlineData("https://host.example.org/../")]
    [InlineData("https://owner@host.example.org")]
    [InlineData("https://host.example.org?token=private")]
    [InlineData("https://host.example.org/#debug")]
    [InlineData("https://host.example.org\\login")]
    public void OriginsMustBeExactHttpsSites(string origin)
    {
        Assert.Throws<ArgumentException>(() => new ChromeOptions(origin).Validate());
    }

    [Fact]
    public void OptionsUseShortFiniteDeadlines()
    {
        Assert.Equal(Origin, new ChromeOptions("HTTPS://DOCS.EXAMPLE.ORG/").Validate().Origin);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChromeOptions(Origin, 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChromeOptions(Origin, 301).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChromeOptions(Origin, ActionTimeoutSeconds: 91).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChromeOptions(Origin, ShareSeconds: 1801).Validate());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("invalid")]
    [InlineData("""{"action":true}""")]
    [InlineData("""{"action":"cdp.send"}""")]
    [InlineData("""{"action":"read_credentials"}""")]
    [InlineData("""{"action":"open","url":"https://docs.example.org/"}""")]
    [InlineData("""{"action":"read_selection","tabId":17}""")]
    [InlineData("""{"action":"current_surface","origin":"https://docs.example.org"}""")]
    [InlineData("""{"action":"current_surface","script":"anything"}""")]
    [InlineData("""{"action":"scroll_up","action":"scroll_down"}""")]
    [InlineData("""{"action":"scroll_down","auto":true}""")]
    [InlineData("""{"action":"scroll_down","params":{}}""")]
    [InlineData("""{"action":"\ud800"}""")]
    public async Task ExtraFieldsAndUnsupportedActionsNeverReachTheExtension(string args)
    {
        await using var f = new ChromeFixture();
        f.Enable();
        var result = await f.Binding.Execute(new("bad", "chrome_tab", args), f.Token);
        Assert.True(result.IsError);
        Assert.Null(f.Bridge.Status.PendingAction);
        Assert.Equal(ChromeState.Pairing, f.Bridge.Status.State);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("version")]
    [InlineData("tab")]
    [InlineData("document")]
    [InlineData("origin")]
    [InlineData("extension")]
    [InlineData("code")]
    [InlineData("empty")]
    public async Task BadHandshakeDoesNotReplaceOrConsumeAValidGrant(string issue)
    {
        await using var f = new ChromeFixture();
        f.Enable();
        if (issue == "caller")
            await f.StartNativeAsync("chrome-extension://other/");
        else
        {
            await f.StartNativeAsync();
            await f.HelloAsync(
                code: issue switch { "empty" => "", "code" => ChromeWire.Encode(RandomNumberGenerator.GetBytes(32)), _ => null },
                origin: issue == "origin" ? "https://different.example.org" : Origin,
                tab: issue == "tab" ? -1 : Tab,
                version: issue == "version" ? 1 : 2,
                document: issue == "document" ? "wrong-id" : DocumentId,
                extension: issue == "extension" ? "foreign" : ChromePackage.ExtensionId);
        }
        Assert.Equal(1, await f.Native.WaitAsync(f.Token));
        Assert.Equal(ChromeState.Pairing, f.Bridge.Status.State);
        await f.ConnectAsync();
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
    }

    [Fact]
    public async Task PairingCodeCannotConnectTwice()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        await f.ConnectAsync();
        await f.StartNativeAsync();
        await f.HelloAsync();
        Assert.Equal(1, await f.Native.WaitAsync(f.Token));
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
    }

    [Fact]
    public async Task LocalSocketNeedsValidProofEvenWhenTheSocketNameIsKnown()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        byte[] key = ChromeWire.Decode(f.Pairing.Code);
        var endpoint = ChromeWire.Endpoint(key);
        Assert.DoesNotContain(f.Pairing.Code, endpoint.ToString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(endpoint.ToString()));
        using (var socket = ChromeWire.LocalSocket())
        {
            await socket.ConnectAsync(endpoint, f.Token);
            using var pipe = new NetworkStream(socket);
            await ChromeWire.WriteAsync(pipe, new
            {
                type = "hello", protocolVersion = 2, entryId = ChromePackage.ExtensionId, tabId = Tab, origin = Origin,
                documentId = DocumentId, nonce = Guid.NewGuid().ToString("N")
            }, f.Token);
            var challenge = await ChromeWire.ReadAsync(pipe, f.Token);
            Assert.Equal("challenge", challenge.Text("type"));
            Assert.DoesNotContain(f.Pairing.Code, challenge.ToString());
            await ChromeWire.WriteAsync(pipe, new { type = "confirm", proof = ChromeWire.Encode(new byte[32]) }, f.Token);
            await Assert.ThrowsAnyAsync<IOException>(() => ChromeWire.ReadAsync(pipe, f.Token));
        }
        await f.ConnectAsync();
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
        Assert.False(Path.Exists(endpoint.ToString()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(16385)]
    [InlineData(int.MaxValue)]
    public async Task NativeFrameLimitsAreCheckedBeforeAllocation(int size)
    {
        using var input = new MemoryStream(BitConverter.GetBytes(size));
        using var output = new MemoryStream();
        int result = await ChromeNativeHost.RunAsync(ChromePackage.ExtensionOrigin, input, output);
        Assert.Equal(1, result);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task NativeFramingIsLengthPrefixedUtf8WithNoAdditionalStdout()
    {
        using var wire = new MemoryStream();
        await ChromeWire.WriteAsync(wire, new { method = "hello" }, default);
        var bytes = wire.ToArray();
        Assert.Equal(bytes.Length - 4, BitConverter.ToInt32(bytes));
        Assert.Equal("""{"method":"hello"}""", Encoding.UTF8.GetString(bytes.AsSpan(4)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ChromeWire.WriteAsync(wire, new { data = new string('x', 16384) }, default));

        byte[] duplicate = """{"type":"hello","type":"unknown"}"""u8.ToArray();
        using var broken = new MemoryStream([.. BitConverter.GetBytes(duplicate.Length), .. duplicate]);
        await Assert.ThrowsAnyAsync<JsonException>(() => ChromeWire.ReadAsync(broken, default));
    }
}