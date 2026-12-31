using System.Buffers.Binary;
using System.Text;
using QwenPaw.Channels;
using static QwenPaw.Telephony.Tests.SipFixture;

namespace QwenPaw.Telephony.Tests;

public sealed class SipChannelTests
{
    private static readonly string Offer = SipAudio.Answer(19200);

    [Fact]
    public async Task DeniesUnauthenticatedRequestBeforeOpeningAnyMedia()
    {
        await using var f = new SipFixture(true);
        await f.SendAsync(f.Request("INVITE", Offer, auth: false));
        var error = await f.ReadAsync();
        Assert.Equal(401, error.Status);
        Assert.StartsWith("Bearer ", error["WWW-Authenticate"]);
        Assert.Empty(error["Authorization"]);
        await f.Run;
        Assert.Equal(0, f.MediaOpened);
        Assert.False(f.Received.Reader.TryRead(out _));
    }

    [Fact]
    public async Task RequiresExactCallerAndLineAndDoesNotAuthorizeBlindSends()
    {
        await using var f = new SipFixture(true);
        await f.SendAsync(f.Request("INVITE", Offer, from: "sip:Alice@example.org") +
            f.Request("MESSAGE", "blocked", to: "sip:PAW@example.org") + f.Request("OPTIONS"));
        Assert.Equal(403, (await f.ReadAsync()).Status);
        Assert.Equal(403, (await f.ReadAsync()).Status);
        Assert.Equal(501, (await f.ReadAsync()).Status);
        Assert.Equal(0, f.MediaOpened);
        Assert.False(f.Received.Reader.TryRead(out _));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Adapter.SendAsync(new(Line), "blind", f.Token));
        Assert.False(new TelephonyAccess([], [Line]).Accepts(Caller, Line));
        Assert.False(new TelephonyAccess([Caller], []).Accepts(Caller, Line));
    }

    [Theory]
    [InlineData("Content-Length: 1\r\nContent-Length: 1")]
    [InlineData("Content-Length: 1\r\nl: 1")]
    [InlineData("Content-Length: -1")]
    [InlineData("Content-Length: 65537")]
    [InlineData("Content-Type: unknown")]
    public async Task RejectsAmbiguousOrUnboundedFraming(string length)
    {
        await using var f = new SipFixture();
        await f.SendAsync(f.Request("MESSAGE", "x").Replace("Content-Length: 1", length));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Run);
        Assert.False(f.Received.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FragmentationCoalescingDeduplicationAndReplyConfirmationWorkInsideCallback()
    {
        await using var f = new SipFixture();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Callback = async (message, ct) =>
        {
            var receipts = await f.Adapter.SendAsync(message.Target, "hi 👋", ct);
            completion.TrySetResult(Assert.Single(receipts));
        };
        var data = Encoding.UTF8.GetBytes(f.Request("MESSAGE", "你好"));
        await f.WriteAsync(data[..13]);
        await f.WriteAsync(data[13..^1]);
        await f.WriteAsync([data[^1], .. data]);
        var frames = new[] { await f.ReadAsync(), await f.ReadAsync(), await f.ReadAsync() };
        var accepted = frames.Where(p => p.Status == 202).ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.Equal(accepted[0].ToTag, accepted[1].ToTag);
        var outgoing = Assert.Single(frames, p => p.Status == 0);
        Assert.Equal(("MESSAGE", Line, Caller, "hi 👋"),
            (outgoing.Method, outgoing.From, outgoing.To, Encoding.UTF8.GetString(outgoing.Body)));
        Assert.Empty(outgoing["Authorization"]);
        var message = await f.Received.Reader.ReadAsync(f.Token);
        Assert.Equal(("sip", "你好", Caller, Line, "sip:message:" + Line),
            (message.Channel, message.Text, message.SenderId, message.Target.ConversationId, message.SessionId));
        Assert.NotNull(message.Target.ThreadId);
        Assert.False(f.Received.Reader.TryRead(out _));
        var response = outgoing.Response(200, "OK", "accepted");
        await f.SendAsync(Encoding.UTF8.GetString(response).Replace(outgoing.CallId, "unknown"));
        await f.WriteAsync(outgoing.Response(100, "Trying", "pending"));
        await f.WriteAsync(response);
        Assert.Equal(outgoing.CallId, await completion.Task.WaitAsync(f.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            f.Adapter.SendAsync(message.Target, "again", f.Token));
    }

    [Fact]
    public async Task TreatsNativeMessageRejectionAsFailureAndRevokesTheTurn()
    {
        await using var f = new SipFixture();
        await f.SendAsync(f.Request("MESSAGE", "hi"));
        Assert.Equal(202, (await f.ReadAsync()).Status);
        var message = await f.Received.Reader.ReadAsync(f.Token);
        var send = f.Adapter.SendAsync(message.Target, "ok", f.Token);
        await f.WriteAsync((await f.ReadAsync()).Response(403, "Forbidden", "no"));
        await Assert.ThrowsAsync<IOException>(() => send);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            f.Adapter.SendAsync(message.Target, "resend", f.Token));
    }

    [Fact]
    public async Task RejectsExternalSdpUnsupportedProfilesAndCallsWithoutSpeech()
    {
        await using var f = new SipFixture(true);
        var offers = new[]
        {
            Offer.Replace("127.0.0.1", "192.0.2.1"),
            Offer.Replace("RTP/AVP 0", "RTP/AVP 8"),
            Offer.Replace("PCMU/8000", "G722/8000"),
            Offer.Replace("19200", "80"),
            Offer.Replace("a=ptime:20", "a=ptime:30"),
            Offer + "c=IN IP4 127.0.0.1\r\n",
            Offer + "m=video 19202 RTP/AVP 99\r\n"
        };
        for (int i = 0; i < offers.Length; i++)
        {
            await f.SendAsync(f.Request("INVITE", offers[i], id: $"offer-{i}"));
            Assert.Equal(488, (await f.ReadAsync()).Status);
        }
        Assert.Equal(0, f.MediaOpened);
        await using var text = new SipFixture();
        await text.SendAsync(text.Request("INVITE", Offer));
        Assert.Equal(488, (await text.ReadAsync()).Status);
    }

    [Fact]
    public void ValidatesG711VectorsAndRejectsRtpReplaysAndSourceChanges()
    {
        Assert.Equal(255, SipAudio.Encode(0));
        Assert.Equal(128, SipAudio.Encode(short.MaxValue));
        Assert.Equal(0, SipAudio.Encode(short.MinValue));
        Assert.Equal(32124, SipAudio.Decode(128));
        Assert.Equal(-32124, SipAudio.Decode(0));
        Assert.Equal(0, SipAudio.Decode(127));
        Assert.Equal(-8, SipAudio.Decode(126));
        var codec = new SipAudio();
        var packet = codec.Pack(new short[160], true);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), ushort.MaxValue);
        Assert.Null(codec.Unpack(packet[..^1]));
        Assert.Null(codec.Unpack([128, 8, .. packet[2..]]));
        Assert.NotNull(codec.Unpack(packet));
        Assert.Null(codec.Unpack(packet));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 0);
        packet[8] ^= 1;
        Assert.Null(codec.Unpack(packet));
        packet[8] ^= 1;
        Assert.NotNull(codec.Unpack(packet));
    }

    [Fact]
    public async Task RepeatedInviteAckTagChecksBidirectionalAudioAndByePreserveTheDialog()
    {
        await using var f = new SipFixture(true);
        var invite = f.Request("INVITE", Offer);
        await f.SendAsync(invite + invite);
        var response = await f.ReadAsync();
        Assert.Equal(200, response.Status);
        Assert.Equal(19300, SipAudio.Offer(Encoding.ASCII.GetString(response.Body)));
        Assert.Equal(response.ToTag, (await f.ReadAsync()).ToTag);
        Assert.Equal(1, f.MediaOpened);
        await f.SendAsync(f.Request("CANCEL") + f.Request("ACK", tag: "wrong") +
            f.Request("BYE", tag: response.ToTag, callerTag: "wrong", sequence: 2));
        Assert.Equal(481, (await f.ReadAsync()).Status);
        Assert.Equal(481, (await f.ReadAsync()).Status);
        var codec = new SipAudio();
        var frame = codec.Pack(new short[160], true);
        frame[12] = 128;
        await f.Rtp.Input.Writer.WriteAsync(frame, f.Token);
        Assert.False(f.Audio.Reader.TryRead(out _));
        await f.SendAsync(f.Request("ACK", tag: response.ToTag));
        var pcm = await f.Audio.Reader.ReadAsync(f.Token);
        Assert.Equal(32124, pcm.Span[0]);
        await f.Speech.Writer.WriteAsync("spoken text", f.Token);
        var first = await f.Received.Reader.ReadAsync(f.Token);
        Assert.Equal(("sip:call-1", Caller, "spoken text"), (first.SessionId, first.SenderId, first.Text));
        var receipts = await f.Adapter.SendAsync(first.Target, "hello", f.Token);
        Assert.StartsWith("sip:audio:", Assert.Single(receipts));
        byte[] head = await f.Rtp.Output.Reader.ReadAsync(f.Token);
        byte[] tail = await f.Rtp.Output.Reader.ReadAsync(f.Token);
        Assert.Equal(128, head[1]);
        Assert.Equal(0, tail[1]);
        Assert.Equal(new byte[] { 128, 0, 255 }, head[12..15]);
        Assert.Equal(254, tail[12]);
        Assert.All(tail[13..], b => Assert.Equal(255, b));
        Assert.Equal(160u, unchecked(BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(4)) -
            BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4))));
        await f.Rtp.Input.Writer.WriteAsync(codec.Pack(new short[160], false), f.Token);
        await f.Speech.Writer.WriteAsync("another", f.Token);
        var second = await f.Received.Reader.ReadAsync(f.Token);
        Assert.NotEqual(first.Target, second.Target);
        await f.SendAsync(f.Request("BYE", sequence: 3, tag: response.ToTag));
        Assert.Equal(200, (await f.ReadAsync()).Status);
        await f.Rtp.Closed.Task.WaitAsync(f.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Adapter.SendAsync(second.Target, "late", f.Token));
    }

    [Fact]
    public async Task SpeechStartInterruptsPlaybackAndNewUtteranceRevokesOldTargets()
    {
        await using var f = new SipFixture(true) { LongAnswer = true };
        await f.SendAsync(f.Request("INVITE", Offer));
        var response = await f.ReadAsync();
        await f.SendAsync(f.Request("ACK", tag: response.ToTag));
        var codec = new SipAudio();
        async Task SpeakAsync(string text)
        {
            await f.Rtp.Input.Writer.WriteAsync(codec.Pack(new short[160], false), f.Token);
            await f.Speech.Writer.WriteAsync(text, f.Token);
        }
        await SpeakAsync("first");
        var first = await f.Received.Reader.ReadAsync(f.Token);
        var playing = f.Adapter.SendAsync(first.Target, "long reply", f.Token);
        await f.Rtp.Output.Reader.ReadAsync(f.Token);
        await SpeakAsync("");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playing);
        await SpeakAsync("second");
        var second = await f.Received.Reader.ReadAsync(f.Token);
        await SpeakAsync("third");
        var third = await f.Received.Reader.ReadAsync(f.Token);
        Assert.Equal("third", third.Text);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Adapter.SendAsync(second.Target, "late", f.Token));
        Assert.False(f.Rtp.Closed.Task.IsCompleted);
    }
}
