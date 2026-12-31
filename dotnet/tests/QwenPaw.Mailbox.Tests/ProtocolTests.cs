using MimeKit;

namespace QwenPaw.Mailbox.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task FreshAuthenticationChecksImapAndSmtpSeparately()
    {
        await using var test = new MailFixture();
        var result = await test.RunAsync("check_auth");
        Assert.True(result.GetProperty("imap_ok").GetBoolean(), string.Join('\n', test.Commands));
        Assert.True(result.GetProperty("smtp_ok").GetBoolean(), string.Join('\n', test.Commands));
        Assert.Empty(test.Sent);
    }

    [Fact]
    public async Task ReadsEnvelopesAndBodiesAheadOfReplyOrForward()
    {
        await using var test = new MailFixture();
        var result = await test.RunAsync("list_messages");
        Assert.Equal("Budget", Assert.Single(result.GetProperty("messages").EnumerateArray()).GetProperty("subject").GetString());
        var message = await test.RunAsync("get_message", new { folder = "INBOX", uid = "41" });
        Assert.Equal("Fixture text.", message.GetProperty("text").GetString()?.Trim());
        Assert.Equal("notes.bin", message.GetProperty("attachments")[0].GetProperty("filename").GetString());
    }

    [Fact]
    public async Task SendsPlainTextWithPrivateBccEnvelopeOnly()
    {
        await using var test = new MailFixture();
        var result = await test.RunAsync("send_message", new
        {
            to = new[] { "amy@example.org" }, cc = "b@example.org", bcc = "private@example.org",
            subject = "Budget", body = "Fixture request"
        });
        Assert.True(result.GetProperty("sent").GetBoolean());
        var source = Assert.Single(test.Sent);
        Assert.DoesNotContain("private@example.org", source);
        Assert.Contains(test.Commands, line => line.StartsWith("RCPT TO:<private@example.org>"));
        using var sent = await MimeMessage.LoadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(source)));
        Assert.Equal("Budget", sent.Subject);
        Assert.Equal("Fixture request", sent.TextBody?.Trim());
    }
}
