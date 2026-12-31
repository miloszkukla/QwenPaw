using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace QwenPaw.Mailbox;

internal sealed class MailTransport(MailboxOptions options, MailProvider provider,
    Func<string, string?> environment, Func<bool, CancellationToken, Task<Stream>>? fixture = null)
{
    private string Credential()
    {
        var value = environment(options.CredentialVariable);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl))
            throw new MailboxException("The selected mailbox credential variable is missing or invalid.");
        return provider.Domain == "gmail.com" ? value.Replace(" ", "") : value;
    }

    private async Task ConnectAsync(MailService client, bool smtp, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string password = Credential();
        string host = smtp ? provider.SmtpHost : provider.ImapHost;
        int port = smtp ? MailProvider.SmtpPort : MailProvider.ImapPort;
        client.Timeout = options.TimeoutSeconds * 1000;
        if (fixture == null)
            await client.ConnectAsync(host, port, SecureSocketOptions.SslOnConnect, token).ConfigureAwait(false);
        else
            await client.ConnectAsync(await fixture(smtp, token).ConfigureAwait(false), host, port,
                SecureSocketOptions.None, token).ConfigureAwait(false);

        await client.AuthenticateAsync(options.Address, password, token).ConfigureAwait(false);
        if (client is ImapClient imap && provider.Identify && imap.Capabilities.Contains("ID"))
            await imap.IdentifyAsync(new ImapImplementation { Name = "QwenPaw", Version = "1.0", Vendor = "QwenPaw" },
                token).ConfigureAwait(false);
    }

    internal async Task<ImapClient> OpenAsync(CancellationToken token)
    {
        var client = new ImapClient();
        try
        {
            await ConnectAsync(client, false, token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal async Task SendAsync(MimeMessage message, CancellationToken token)
    {
        using var client = new SmtpClient();
        await ConnectAsync(client, true, token).ConfigureAwait(false);
        // A successful DATA response commits delivery. A failed QUIT must never prompt a resubmission.
        await client.SendAsync(message, token).ConfigureAwait(false);
    }

    internal async Task<object> CheckAsync(CancellationToken token)
    {
        bool imap = false, smtp = false;
        try
        {
            using var receive = await OpenAsync(token).ConfigureAwait(false);
            await receive.Inbox.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);
            imap = true;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MailboxException))
        {
            token.ThrowIfCancellationRequested();
        }
        try
        {
            using var send = new SmtpClient();
            await ConnectAsync(send, true, token).ConfigureAwait(false);
            smtp = true;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MailboxException))
        {
            token.ThrowIfCancellationRequested();
        }
        return new { email = options.Address, imap_host = provider.ImapHost, smtp_host = provider.SmtpHost,
            imap_ok = imap, smtp_ok = smtp };
    }
}
