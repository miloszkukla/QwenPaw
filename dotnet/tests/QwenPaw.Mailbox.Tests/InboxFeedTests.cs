namespace QwenPaw.Mailbox.Tests;

public sealed class InboxFeedTests
{
    [Fact]
    public async Task ANewAccountStartsAtTheCurrentUidAndQueuesOnlyFreshMessages()
    {
        await using var test = new MailFixture();
        Assert.Empty(await test.Service.PollAsync(test.Token));
        Assert.Empty(test.Service.Access.Pending);
        Assert.DoesNotContain(test.Commands, c => c.Contains("BODY.PEEK"));
        test.Uid++;
        Assert.Empty(await test.Service.PollAsync(test.Token));
        var pending = Assert.Single(test.Service.Access.Pending);
        Assert.Equal("amy@example.org", pending.Address);
        var message = Assert.Single(pending.Messages);
        Assert.True(message.Verified);
        Assert.Equal(42u, message.Uid);
        Assert.Equal("Fixture text.", message.Preview.Trim());
        Assert.Contains(test.Commands, c => c.Contains("BODY.PEEK[]<0.65536>"));
        test.Service.Access.Approve(pending.Address);
        var reopened = test.Reopen();
        Assert.Equal(message, Assert.Single(await reopened.PollAsync(test.Token)));
        reopened.Access.Acknowledge(message.UidValidity, message.Uid);
        Assert.Empty(await reopened.PollAsync(test.Token));
        test.Uid++;
        Assert.Equal(43u, Assert.Single(await reopened.PollAsync(test.Token)).Uid);
        test.UidValidity++;
        test.Uid = 1;
        Assert.Empty(await reopened.PollAsync(test.Token));
        Assert.Empty(reopened.Access.Approved);
    }

    [Fact]
    public async Task SpoofedFromIsPendingEvenWhenAddressIsAllowed()
    {
        await using var test = new MailFixture { Authentication = "dmarc=fail header.from=example.org" };
        test.Service.Access.SetRule("amy@example.org", true);
        await test.Service.PollAsync(test.Token);
        test.Uid++;
        Assert.Empty(await test.Service.PollAsync(test.Token));
        var pending = Assert.Single(test.Service.Access.Pending);
        Assert.False(Assert.Single(pending.Messages).Verified);
        Assert.NotEqual("amy@example.org", pending.Address);
    }

    [Fact]
    public async Task FirstMessageAfterAnEmptyBaselineCanBeBlockedWithoutChangingMailboxFlags()
    {
        await using var test = new MailFixture { Empty = true };
        await test.Service.PollAsync(test.Token);
        test.Service.Access.SetRule("*@example.org", false);
        test.Empty = false;
        Assert.Empty(await test.Service.PollAsync(test.Token));
        Assert.Empty(test.Service.Access.Pending);
        Assert.DoesNotContain(test.Commands, c => c.Contains("STORE"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleNotificationWakesTheWatcherAndReadsOnlyTheNewDelivery(bool disconnectOnce)
    {
        await using var test = new MailFixture(accessControl: false) { Empty = true, Idling = true, DisconnectOnce = disconnectOnce };
        await using var watcher = test.Service.WatchAsync(cancellationToken: test.Token).GetAsyncEnumerator();
        Assert.True(await watcher.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(42u, watcher.Current.Uid);
        Assert.Contains("IDLE", test.Commands);
        Assert.Single(test.Commands, c => c.Contains("BODY.PEEK"));
    }
}
