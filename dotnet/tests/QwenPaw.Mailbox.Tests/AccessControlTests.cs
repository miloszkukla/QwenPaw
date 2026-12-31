namespace QwenPaw.Mailbox.Tests;

public sealed class AccessControlTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-mail-access-");
    private MailAccessControl Open() => new(_root.FullName);
    private static MailNotice Notice(uint uid, string sender = "amy@example.org", bool verified = true) =>
        new(7, uid, sender, $"note {uid}", DateTimeOffset.UnixEpoch.AddMinutes(uid), verified, "preview", "Amy");

    [Fact]
    public void ApprovalReplaysAllNewMailDurablyAndAcknowledgesOnlyOneUid()
    {
        var access = Open();
        access.Reset(7, 0, null);
        access.Receive([Notice(2), Notice(1), Notice(2)], true);
        Assert.Empty(access.Approved);
        Assert.Equal(MailSenderStatus.Pending, access.Check("Amy@example.org"));
        access.Annotate("AMY@example.org", "Colleague");
        var pending = Assert.Single(Open().Pending);
        Assert.Equal("Colleague", pending.Remark);
        Assert.Equal([1u, 2u], pending.Messages.Select(x => x.Uid));
        Open().Approve(pending.Address);
        Assert.Empty(access.Pending);
        Assert.Equal("Colleague", Assert.Single(access.Rules).Remark);
        access.Receive([Notice(3), Notice(2)], true);
        Open().Acknowledge(6, 1);
        Assert.Equal(3, access.Approved.Count);
        Open().Acknowledge(7, 1);
        Assert.Equal([2u, 3u], access.Approved.Select(x => x.Uid));
        Assert.Equal(MailSenderStatus.Allowed, access.Check("amy@example.org"));
    }

    [Fact]
    public void ExactRulesTakePriorityOverDomainRulesAndNeverMatchSubdomains()
    {
        var access = Open();
        access.SetRule("*@EXAMPLE.ORG", false);
        access.SetRule("Amy@example.org", true);
        Assert.Equal(MailSenderStatus.Allowed, access.Check("amy@example.org"));
        Assert.Equal(MailSenderStatus.Blocked, access.Check("other@example.org"));
        Assert.Equal(MailSenderStatus.Unknown, access.Check("other@sub.example.org"));
        access.Reset(7, 0, null);
        access.Receive([Notice(1), Notice(2, "other@example.org")], true);
        Assert.Single(access.Approved);
        Assert.Empty(access.Pending);
        access.SetRule("amy@example.org", false);
        Assert.Empty(access.Approved);
        access.RemoveRule("amy@example.org");
        Assert.Equal(MailSenderStatus.Blocked, access.Check("amy@example.org"));
    }

    [Fact]
    public void HeaderOnlyIdentitiesCannotInheritOrGrantTrustForLaterMail()
    {
        var access = Open();
        access.Reset(7, 0, null);
        access.SetRule("*@example.org", true);
        access.Receive([Notice(1, verified: false), Notice(2, verified: false)], true);
        Assert.Empty(access.Approved);
        Assert.Equal(2, access.Pending.Count);
        access.Approve(Notice(1, verified: false).Key);
        Assert.Equal(1u, Assert.Single(access.Approved).Uid);
        Assert.Single(access.Rules);
        access.Block(Notice(2, verified: false).Key);
        Assert.Empty(access.Pending);
        Assert.Single(access.Rules);
        access.Receive([Notice(3, verified: false)], true);
        Assert.Equal(3u, Assert.Single(Assert.Single(access.Pending).Messages).Uid);
    }

    [Fact]
    public void DismissDoesNotReplayOldMailAndUidValidityChangesDropStaleEvents()
    {
        var access = Open();
        access.Reset(7, 4, null);
        access.Receive([Notice(3), Notice(5)], true);
        access.Dismiss("amy@example.org");
        access.Receive([Notice(6)], true);
        access.Approve("amy@example.org");
        Assert.Equal(6u, Assert.Single(access.Approved).Uid);
        access.Reset(9, 0, 7);
        access.Receive([Notice(7)], true);
        Assert.Empty(access.Approved);
        Assert.Single(access.Rules);
        access.Receive([Notice(1) with { UidValidity = 9 }], true);
        Assert.Equal(9u, Assert.Single(access.Approved).UidValidity);
    }

    [Fact]
    public async Task ConcurrentEditsAcrossClientsPreserveIndependentRules()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            Open().SetRule($"user{i}@example.org", i % 2 == 0))));
        Assert.Equal(12, Open().Rules.Count);
    }

    [Theory]
    [InlineData("*@*")]
    [InlineData("*@*.example.org")]
    [InlineData("amy@invalid.local")]
    [InlineData("amy@example.org\r\nother@example.org")]
    [InlineData("Name <amy@example.org>")]
    [InlineData("amy@example.org,other@example.org")]
    public void RejectsMalformedOrUnboundedSenderRules(string value) =>
        Assert.Throws<ArgumentException>(() => Open().SetRule(value, true));

    public void Dispose() => _root.Delete(recursive: true);
}
