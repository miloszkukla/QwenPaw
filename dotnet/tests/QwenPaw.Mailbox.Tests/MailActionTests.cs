using System.Text;
using MimeKit;

namespace QwenPaw.Mailbox.Tests;

public sealed class MailActionTests
{
    [Fact]
    public async Task ReplyIncludesConversationAndRejectsAnUnreviewedAlternateAddress()
    {
        await using var test = new MailFixture { ReplyTo = "other@example.org" };
        var first = await test.CallAsync("reply_message", new { folder = "INBOX", uid = 41, body = "yes" });
        Assert.True(first.IsError);
        Assert.Empty(test.Sent);
        var result = await test.RunAsync("reply_message", new
        {
            folder = "INBOX", uid = 41, body = "yes", expected_recipient = "other@example.org"
        });
        Assert.True(result.GetProperty("sent").GetBoolean());
        using var sent = await MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(test.Sent))));
        Assert.Equal("Re: Budget", sent.Subject);
        Assert.Equal("other@example.org", Assert.Single(sent.To.Mailboxes).Address);
        Assert.Equal("first@example.org", sent.InReplyTo);
        Assert.Equal(["root@example.org", "first@example.org"], sent.References);
    }

    [Fact]
    public async Task ForwardIncludesOriginalAttachmentAndHeaders()
    {
        await using var test = new MailFixture();
        await test.RunAsync("forward_message", new { folder = "INBOX", uid = "41", to = "other@example.org" });
        using var sent = await MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(test.Sent))));
        Assert.Equal("Fwd: Budget", sent.Subject);
        var original = Assert.IsType<MessagePart>(Assert.Single(sent.Attachments));
        Assert.Equal("first@example.org", original.Message!.MessageId);
        Assert.Equal("notes.bin", Assert.IsType<MimePart>(Assert.Single(original.Message.Attachments)).FileName);
    }

    [Fact]
    public async Task AttachmentsRoundTripInsideTheSelectedWorkspace()
    {
        await using var test = new MailFixture();
        var data = await test.RunAsync("get_attachment", new { folder = "INBOX", uid = "41", attachment = "0" });
        Assert.Equal("AQID", data.GetProperty("data_base64").GetString());
        var saved = await test.RunAsync("get_attachment",
            new { folder = "INBOX", uid = "41", attachment = "notes.bin", save_path = "attachments/" });
        Assert.Equal("attachments/notes.bin", saved.GetProperty("saved_path").GetString());
        var bytes = await File.ReadAllBytesAsync(Path.Combine(test.Workspace.Root, "attachments", "notes.bin"));
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        var duplicate = await test.CallAsync("get_attachment",
            new { folder = "INBOX", uid = "41", attachment = "0", save_path = "attachments/" });
        Assert.True(duplicate.IsError);
        Assert.Empty(Directory.GetFiles(test.Workspace.Root, "*.tmp"));
        var failure = await test.CallAsync("get_attachment",
            new { folder = "INBOX", uid = "41", attachment = "0", save_path = "../escape.bin" });
        Assert.True(failure.IsError);
        Assert.False(File.Exists(Path.Combine(test.Workspace.Root, "..", "escape.bin")));
        Assert.DoesNotContain(test.Commands, c => c.StartsWith("SELECT "));
    }

    [Theory]
    [InlineData("read", "+FLAGS.SILENT", "\\Seen")]
    [InlineData("unread", "-FLAGS.SILENT", "\\Seen")]
    [InlineData("flagged", "+FLAGS.SILENT", "\\Flagged")]
    [InlineData("unflagged", "-FLAGS.SILENT", "\\Flagged")]
    public async Task AppliesOnlyRequestedFlags(string mark, string operation, string flag)
    {
        await using var test = new MailFixture();
        var result = await test.RunAsync("mark_messages", new { folder = "INBOX", uids = new[] { "41", "41" }, mark });
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        string line = Assert.Single(test.Commands, c => c.StartsWith("UID STORE"));
        Assert.Contains("41 " + operation, line);
        Assert.Contains(flag, line);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteNeverUsesFolderWideExpunge(bool uidPlus)
    {
        await using var test = new MailFixture { UidPlus = uidPlus };
        var result = await test.RunAsync("delete_message", new { folder = "INBOX", uid = "41", uidvalidity = 7 });
        Assert.Equal(uidPlus, result.GetProperty("expunged").GetBoolean());
        Assert.Contains(test.Commands, c => c.StartsWith("UID STORE 41") && c.Contains("\\Deleted"));
        Assert.Equal(uidPlus, test.Commands.Contains("UID EXPUNGE 41"));
        Assert.DoesNotContain("EXPUNGE", test.Commands);
        Assert.DoesNotContain("CLOSE", test.Commands);
    }

    [Fact]
    public async Task StaleUidValidityOrMissingUidPreventsMutation()
    {
        await using var test = new MailFixture();
        var stale = await test.CallAsync("delete_message", new { folder = "INBOX", uid = "41", uidvalidity = 99 });
        Assert.True(stale.IsError);
        Assert.Contains("validity", stale.Text);
        var missing = await test.CallAsync("move_message", new { folder = "INBOX", uid = 55, target_folder = "Archive" });
        Assert.True(missing.IsError);
        Assert.DoesNotContain(test.Commands, c => c.StartsWith("UID STORE") || c.StartsWith("UID MOVE"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsesUidMoveOrAnAcknowledgedCopyBeforeTargetedRemoval(bool move)
    {
        await using var test = new MailFixture { Move = move };
        var result = await test.RunAsync("move_message", new { folder = "INBOX", uid = "41", target_folder = "Archive" });
        Assert.True(result.GetProperty("moved").GetBoolean());
        Assert.Contains(test.Commands, c => c.StartsWith(move ? "UID MOVE 41" : "UID COPY 41") && c.Contains("Archive"));
        Assert.Equal(!move, test.Commands.Contains("UID EXPUNGE 41"));
        Assert.DoesNotContain("EXPUNGE", test.Commands);
    }

    [Fact]
    public async Task RestrictedProviderAppendsTheOriginalBeforeMarkingForRemoval()
    {
        await using var test = new MailFixture("163.com") { Move = false, UidPlus = false };
        var result = await test.RunAsync("move_message", new { folder = "INBOX", uid = 41, target_folder = "Archive" });
        Assert.False(result.GetProperty("source_removed").GetBoolean());
        var log = test.Commands.ToList();
        var append = log.FindIndex(c => c.StartsWith("APPEND Archive"));
        Assert.True(append >= 0);
        Assert.True(append < log.FindIndex(c => c.StartsWith("UID STORE 41")));
        Assert.DoesNotContain(log, c => c.Contains("EXPUNGE"));
    }

    [Fact]
    public async Task AFailedCopyLeavesTheSourceIntact()
    {
        await using var test = new MailFixture { Move = false, RejectCopy = true };
        var result = await test.CallAsync("move_message", new { folder = "INBOX", uid = "41", target_folder = "Archive" });
        Assert.True(result.IsError);
        Assert.Contains(test.Commands, c => c.StartsWith("UID COPY 41"));
        Assert.DoesNotContain(test.Commands, c => c.StartsWith("UID STORE") || c.Contains("EXPUNGE"));
    }
}
