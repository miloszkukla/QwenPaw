using MimeKit;

namespace QwenPaw.Mailbox.Tests;

public sealed class SenderIdentityTests
{
    [Theory]
    [InlineData("mx.google.com", "mx.google.com", "dmarc=pass header.from=example.org", "amy@example.org")]
    [InlineData("mx.google.com", "mx.google.com", "dkim=pass header.d=example.org", "amy@example.org")]
    [InlineData("mx.google.com", "mx.google.com", "dkim=pass header.i=@example.org", "amy@example.org")]
    [InlineData("mx.google.com", "mx.google.com", "spf=pass smtp.mailfrom=bounce@mailer.example", "bounce@mailer.example")]
    [InlineData("mx.google.com", "mx.google.com", "dkim=pass header.d=bad.example", null)]
    [InlineData("mx.google.com", "mx.google.com", "dkim=pass header.d=example.org.attacker.invalid", null)]
    [InlineData("mx.google.com", "mx.google.com", "dmarc=fail header.from=example.org", null)]
    [InlineData("mx.google.com", "mx.google.com.invalid", "dmarc=pass header.from=example.org", null)]
    [InlineData("mx.google.com.invalid", "mx.google.com", "dmarc=pass header.from=example.org", null)]
    [InlineData("evilgoogle.com", "evilgoogle.com", "dmarc=pass header.from=example.org", null)]
    public void RequiresReceiverAndAnAlignedAuthenticationResult(string receiver, string auth, string result, string? expected)
    {
        using var message = Message(receiver);
        message.Headers.Add("Authentication-Results", $"{auth}; {result}");
        string? address = SenderIdentity.Verified(MailProvider.ForAddress("test@gmail.com"), message);
        Assert.Equal(expected, address);
    }

    [Fact]
    public void ReceiverNamesInsideCommentsCannotAuthenticateASender()
    {
        using var message = Message("mail.example.net");
        message.Headers[HeaderId.Received] =
            "from mail.example.org (by mx.google.com) by mail.example.net with SMTP id abc; 10 Oct 2026 10:00:00 +0000";
        message.Headers.Add("Authentication-Results", "mx.google.com; dmarc=pass header.from=example.org");
        Assert.Null(SenderIdentity.Verified(MailProvider.ForAddress("test@gmail.com"), message));
    }

    [Fact]
    public void LaterHeadersCannotOverrideFirstReceiverFailure()
    {
        using var message = Message("mx.google.com");
        message.Headers.Add("Authentication-Results", "mx.google.com; dmarc=fail header.from=example.org");
        message.Headers.Add("Authentication-Results", "mx.google.com; dmarc=pass header.from=example.org");
        Assert.Null(SenderIdentity.Verified(MailProvider.ForAddress("test@gmail.com"), message));
    }

    [Fact]
    public void AReturnPathAloneNeverProvesIdentity()
    {
        using var message = Message("mx.google.com");
        message.Headers.Add("Return-Path", "<amy@example.org>");
        Assert.Null(SenderIdentity.Verified(MailProvider.ForAddress("test@gmail.com"), message));
    }

    [Fact]
    public void NetEaseUsesOnlyTheReceiptBoundToTheProviderTransaction()
    {
        using var message = Message("mx16");
        message.Headers.Add("Authentication-Results", "mx16; dmarc=pass header.from=example.org");
        var provider = MailProvider.ForAddress("test@163.com");
        Assert.Null(SenderIdentity.Verified(provider, message));
        message.Headers.Add("X-CM-TRANSID", "testid");
        Assert.Equal("amy@example.org", SenderIdentity.Verified(provider, message));
        message.Headers.Add("Authentication-Results", "mx16; dmarc=fail header.from=example.org");
        Assert.Null(SenderIdentity.Verified(provider, message));
    }

    private static MimeMessage Message(string receiver)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("amy@example.org"));
        message.Headers.Add("Received", $"from mx.example.org by {receiver} with ESMTP id testid; 10 Oct 2026 10:00:00 +0000");
        return message;
    }
}
