using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QwenPaw.Channels;

namespace QwenPaw.Telephony.Tests;

public sealed class LoopbackTests
{
    private static void RequireLoopback()
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied || ex.NativeErrorCode == 1)
        {
            Assert.Skip("This runner prohibits local sockets.");
        }
    }

    [Fact]
    public async Task PrivateKestrelRejectsUnauthenticatedRequestsAndReleasesItsEndpoint()
    {
        RequireLoopback();
        await using var handler = new SipFixture(start: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(handler.Token);
        var variable = "AZURE_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString("N"));
        AzureBotChannel channel;
        try
        {
            channel = new AzureBotChannel(new(["sender"], ["service:conversation"]), 0,
                appIdVariable: variable, appPasswordVariable: variable);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        using var adapter = channel;
        var listen = adapter.RunAsync(handler, stop.Token);
        try
        {
            while (adapter.Address == null)
            {
                if (listen.IsCompleted) await listen;
                await Task.Delay(10, handler.Token);
            }
            var url = adapter.Address;
            Assert.Equal("127.0.0.1", url.Host);
            await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.RunAsync(handler, stop.Token));
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            using var response = await http.PostAsync(new Uri(url, "/api/messages"), new StringContent("{}"), handler.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.False(handler.Received.Reader.TryRead(out _));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listen);
        }
        Assert.Null(adapter.Address);
    }

    [Fact]
    public async Task AuthenticatedTcpDialogPinsLocalUdpPeerAndStopsWithTheListener()
    {
        RequireLoopback();
        await using var f = new SipFixture(voice: true, start: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var listen = f.Adapter.RunAsync(f, stop.Token);
        try
        {
            var endpoint = Assert.IsType<IPEndPoint>(f.Adapter.LocalEndpoint);
            Assert.Equal(IPAddress.Loopback, endpoint.Address);
            using var client = new TcpClient();
            await client.ConnectAsync(endpoint, f.Token);
            var stream = client.GetStream();
            var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = Assert.IsType<IPEndPoint>(peer.Client.LocalEndPoint).Port;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(f.Request("INVITE", SipAudio.Answer(port))), f.Token);
            var ok = Assert.IsType<SipPacket>(await SipPacket.ReadAsync(reader, f.Token));
            Assert.Equal(200, ok.Status);
            int remote = Assert.IsType<int>(SipAudio.Offer(Encoding.ASCII.GetString(ok.Body)));
            var target = new IPEndPoint(IPAddress.Loopback, remote);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(f.Request("ACK", tag: ok.ToTag)), f.Token);
            var codec = new SipAudio();
            using var unrelated = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await unrelated.SendAsync(codec.Pack(new short[160], true), target, f.Token);
            var frame = codec.Pack(new short[160], true);
            frame[12] = 128;
            await peer.SendAsync(frame, target, f.Token);
            var samples = await f.Audio.Reader.ReadAsync(f.Token);
            Assert.Equal(32124, samples.Span[0]);
            await f.Speech.Writer.WriteAsync("test transcript", f.Token);
            var message = await f.Received.Reader.ReadAsync(f.Token);
            Assert.Equal("test transcript", message.Text);
            Assert.Single(await f.Adapter.SendAsync(message.Target, "test reply", f.Token));
            var audio = await peer.ReceiveAsync(f.Token);
            Assert.Equal(target, audio.RemoteEndPoint);
            Assert.Equal(172, audio.Buffer.Length);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(f.Request("BYE", tag: ok.ToTag, sequence: 2)), f.Token);
            Assert.Equal(200, (await SipPacket.ReadAsync(reader, f.Token))!.Status);
            await reader.CompleteAsync();
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listen);
        }
        Assert.Null(f.Adapter.LocalEndpoint);
    }
}
