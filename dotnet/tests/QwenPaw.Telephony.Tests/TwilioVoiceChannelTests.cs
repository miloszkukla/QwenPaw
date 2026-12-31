using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using QwenPaw.Channels;
using static QwenPaw.Telephony.Tests.TwilioFixture;

namespace QwenPaw.Telephony.Tests;

public sealed class TwilioVoiceChannelTests
{
    [Fact]
    public void RequiresHttpsBaseAndEnvironmentCredentials()
    {
        using var f = new TwilioFixture();
        Assert.Equal("voice", f.Voice.Name);
        foreach (var url in new[] { "http://host", "https://user@host", "https://host/?x=1", "https://host/#x" })
            Assert.Throws<ArgumentException>(() =>
                new TwilioVoiceChannel(f.Access, new Uri(url), 0, f.AccountVariable, f.TokenVariable));
        Assert.Throws<InvalidOperationException>(() =>
            new TwilioVoiceChannel(f.Access, new Uri(Public), 0, f.AccountVariable, Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task VerifiesPublicUrlRawQueryAndAllDecodedFields()
    {
        using var f = new TwilioFixture();
        await f.IncomingAsync();
        Assert.Equal(403, await f.SubmitAsync(f.Post(signedBase: "https://untrusted.example")));
        Assert.Equal(403, await f.SubmitAsync(f.Post(signedQuery: "?x=a/b&x=two+three")));
        Assert.Equal(403, await f.SubmitAsync(f.Post(signedQuery: "?x=two+three&x=a%2Fb")));
        var unsigned = f.Post();
        unsigned.Request.Headers.Remove("X-Twilio-Signature");
        Assert.Equal(403, await f.SubmitAsync(unsigned));
        var duplicate = f.Post();
        duplicate.Request.Headers.Append("X-Twilio-Signature", "extra");
        Assert.Equal(403, await f.SubmitAsync(duplicate));

        var data = f.Fields();
        data.Add("Extra", "one + two");
        var tampered = f.Post(form: data);
        tampered.Request.Body = f.Post().Request.Body;
        Assert.Equal(403, await f.SubmitAsync(tampered));
        var ambiguous = f.Post();
        var body = ((MemoryStream)ambiguous.Request.Body).ToArray();
        ambiguous.Request.Body = new MemoryStream([.. body, .. "&From=%2B15550101"u8]);
        Assert.Equal(403, await f.SubmitAsync(ambiguous));
        Assert.Equal(404, await f.SubmitAsync(f.Post("/voice/other")));
    }

    [Theory]
    [InlineData("From", "+15550101 ")]
    [InlineData("To", "+155501020")]
    [InlineData("AccountSid", "AC-other")]
    [InlineData("From", "")]
    [InlineData("To", "")]
    public async Task RequiresSignedAccountAndExactAllowlists(string key, string value)
    {
        using var f = new TwilioFixture();
        var fields = f.Fields();
        fields[key] = value;
        Assert.Equal(403, await f.SubmitAsync(f.Post(form: fields)));
    }

    [Fact]
    public async Task UpgradeBindsOriginalQueryAndConsumesOneUnexpiredTicket()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        var uri = await f.IncomingAsync();
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(uri, socket, Public + "/voice/ws")));
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(uri, socket, "wss://untrusted.example/voice/ws" + uri.Query)));
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(new Uri(uri.AbsoluteUri + "&token=extra"), socket)));
        var unsigned = f.Upgrade(uri, socket);
        unsigned.Request.Headers.Remove("X-Twilio-Signature");
        Assert.Equal(403, await f.SubmitAsync(unsigned));
        Assert.False(socket.Accepted);
        socket.Push(new { type = "prompt", voicePrompt = "before setup" });
        await f.SubmitAsync(f.Upgrade(uri, socket, Public + "/voice/ws" + uri.Query));
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.ClosedWith);
        Assert.True(socket.Disposed);
        Assert.False(f.HasMessage);
        using var other = new TwilioSocket();
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(uri, other)));
        var expired = await f.IncomingAsync();
        f.Expire();
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(expired, other)));
        Assert.False(other.Accepted);
    }

    [Theory]
    [InlineData("callSid")]
    [InlineData("from")]
    [InlineData("to")]
    [InlineData("accountSid")]
    [InlineData("duplicate")]
    public async Task SetupCannotChangeSignedIdentityOrBeRepeated(string invalid)
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        if (invalid == "duplicate")
        {
            socket.Setup();
            socket.Setup();
        }
        else
        {
            var setup = new Dictionary<string, string>
            {
                ["type"] = "setup", ["callSid"] = Sid, ["from"] = From, ["to"] = To,
                ["accountSid"] = f.Account
            };
            setup[invalid] = "mismatch";
            socket.Push(setup);
        }
        socket.Prompt("denied");
        socket.Disconnect();
        await f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.ClosedWith);
        Assert.False(f.HasMessage);
    }

    [Fact]
    public async Task MalformedAndOversizedFramesAreClosed()
    {
        using var f = new TwilioFixture();
        using var malformed = new TwilioSocket();
        malformed.PushRaw("{"u8.ToArray());
        await f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), malformed));
        Assert.Equal(WebSocketCloseStatus.InvalidPayloadData, malformed.ClosedWith);
        using var giant = new TwilioSocket();
        giant.PushRaw(new byte[65537]);
        await f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), giant));
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, giant.ClosedWith);
        Assert.False(f.HasMessage);
    }

    [Fact]
    public async Task HandlerCanAwaitReplyAndNextTurnOnSameCall()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        f.Callback = async (message, ct) =>
        {
            var ids = await f.Voice.SendAsync(message.Target, "  direct  ", ct);
            Assert.Equal(message.Target.ThreadId, Assert.Single(ids));
        };
        var running = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        socket.Setup();
        socket.Push(new { type = "dtmf", digit = "1" });
        socket.Push(new { type = "prompt", voicePrompt = "partial", last = false });
        socket.Prompt("hello 👋");
        var first = await f.NextAsync();
        Assert.Equal(From, first.SenderId);
        Assert.Equal(To, first.Target.ConversationId);
        Assert.Equal("voice:" + Sid, first.SessionId);
        Assert.Equal("voice", first.Channel);
        Assert.False(first.IsGroup);
        Assert.Equal("hello 👋", first.Text);
        Assert.StartsWith("voice:reply:", first.Target.ThreadId);
        var frame = Assert.Single(socket.Sent);
        Assert.Equal("text", frame.GetProperty("type").GetString());
        Assert.Equal("  direct  ", frame.GetProperty("token").GetString());
        Assert.True(frame.GetProperty("last").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(first.Target, "again", f.Token));
        socket.Prompt("next");
        var next = await f.NextAsync();
        Assert.Equal(first.SessionId, next.SessionId);
        Assert.NotEqual(first.Target, next.Target);
        Assert.NotEqual(first.EventId, next.EventId);
        Assert.Equal(2, socket.Sent.Count);
        socket.Disconnect();
        await running;
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task SupersededAlteredAndDisconnectedTargetsCannotSend()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        var running = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        socket.Setup();
        socket.Prompt("first");
        var first = await f.NextAsync();
        socket.Prompt("second");
        var second = await f.NextAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(first.Target, "old", f.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Voice.SendAsync(new(To), "bare", f.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            f.Voice.SendAsync(second.Target with { ConversationId = "elsewhere" }, "denied", f.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Voice.SendAsync(second.Target with { ConversationId = "+15550103" }, "changed", f.Token));
        socket.Disconnect();
        await running;
        using var replacement = new TwilioSocket();
        var reopened = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), replacement));
        replacement.Setup();
        replacement.Prompt("replacement");
        var next = await f.NextAsync();
        Assert.NotEqual(first.EventId, next.EventId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(second.Target, "stale", f.Token));
        Assert.Empty(socket.Sent);
        Assert.Empty(replacement.Sent);
        replacement.Disconnect();
        await reopened;
    }

    [Fact]
    public async Task InterruptCancelsInFlightHandlerAndInvalidatesReply()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        var started = new TaskCompletionSource<ChannelTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Callback = async (message, ct) =>
        {
            if (message.Text != "before")
                return;
            started.SetResult(message.Target);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                interrupted.TrySetResult();
            }
        };
        var running = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        socket.Setup();
        socket.Prompt("before");
        var target = await started.Task.WaitAsync(f.Token);
        socket.Push(new { type = "interrupt" });
        await interrupted.Task.WaitAsync(f.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(target, "late", f.Token));
        socket.Prompt("after");
        Assert.Equal("after", (await f.NextAsync()).Text);
        await f.Stop.CancelAsync();
        await running;
        Assert.True(socket.Disposed);
        Assert.Empty(socket.Sent);
    }

    [Fact]
    public async Task CancellationAndLimitsPreserveTargetButAnUncertainSendConsumesIt()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        var running = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        socket.Setup();
        socket.Prompt("ready");
        var message = await f.NextAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Voice.SendAsync(message.Target, "cancel", new CancellationToken(true)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            f.Voice.SendAsync(message.Target, new string('a', 4097), f.Token));
        socket.FailSend = true;
        await Assert.ThrowsAsync<IOException>(() => f.Voice.SendAsync(message.Target, "attempt", f.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(message.Target, "again", f.Token));
        socket.Disconnect();
        await running;
        Assert.Empty(socket.Sent);
    }

    [Fact]
    public async Task OnlySignedTerminalStatusRevokesLiveCallAndPendingTickets()
    {
        using var f = new TwilioFixture();
        using var socket = new TwilioSocket();
        var running = f.SubmitAsync(f.Upgrade(await f.IncomingAsync(), socket));
        socket.Setup();
        socket.Prompt("live");
        var message = await f.NextAsync();
        var pending = await f.IncomingAsync();
        var form = f.Fields();
        form.Add("CallStatus", "ringing");
        Assert.Equal(204, await f.SubmitAsync(f.Post(Status, form)));
        form["CallStatus"] = "completed";
        Assert.Equal(403, await f.SubmitAsync(f.Post(Status, form, signedQuery: "")));
        form["From"] = "another";
        Assert.Equal(403, await f.SubmitAsync(f.Post(Status, form)));
        Assert.False(running.IsCompleted);
        form.Remove("From");
        form.Remove("To");
        Assert.Equal(204, await f.SubmitAsync(f.Post(Status, form)));
        await running;
        Assert.True(socket.Disposed);
        Assert.Equal(204, await f.SubmitAsync(f.Post(Status, form)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Voice.SendAsync(message.Target, "late", f.Token));
        using var stale = new TwilioSocket();
        Assert.Equal(403, await f.SubmitAsync(f.Upgrade(pending, stale)));
        Assert.False(stale.Accepted);
    }
}
