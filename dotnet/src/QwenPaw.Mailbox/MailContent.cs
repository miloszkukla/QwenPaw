using System.Globalization;
using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace QwenPaw.Mailbox;

public sealed partial class MailboxService
{
    private static object Detail(IMailFolder folder, uint uid, MimeMessage message)
    {
        string? text = message.TextBody, html = message.HtmlBody;
        return new
        {
            folder = folder.FullName,
            uid = uid.ToString(CultureInfo.InvariantCulture),
            uidvalidity = folder.UidValidity,
            message_id = message.MessageId, in_reply_to = message.InReplyTo, references = message.References.TakeLast(64).ToArray(),
            date = message.Date, subject = Clip(message.Subject, 1024),
            from = Addresses(message.From), to = Addresses(message.To), cc = Addresses(message.Cc),
            reply_to = Addresses(message.ReplyTo),
            text = Clip(text, 48000), html = Clip(html, 48000),
            truncated = text?.Length > 48000 || html?.Length > 48000 || message.Attachments.Skip(100).Any(),
            attachments = message.Attachments.Take(100).Select((part, index) =>
                new { index, filename = Filename(part), media_type = part.ContentType.MimeType }).ToArray()
        };
    }

    private static string Filename(MimeEntity part)
    {
        string? name = part.ContentDisposition?.FileName ?? part.ContentType.Name;
        if (string.IsNullOrWhiteSpace(name))
            return part is MessagePart ? "message.eml" : "attachment.bin";
        name = Path.GetFileName(name.Replace('\\', '/'));
        return name.Length is 0 or > 200 || name.StartsWith('.') || name.Any(c => char.IsControl(c) || c == ':')
            ? "attachment.bin" : name;
    }

    private async Task<object> AttachmentAsync(MailCall call, MimeMessage message, CancellationToken token)
    {
        string selector = call["attachment"];
        var parts = message.Attachments.Take(100).ToArray();
        MimeEntity? part;
        if (int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            part = parts.ElementAtOrDefault(index);
        else
        {
            var matches = parts.Where(p => Filename(p) == selector).ToArray();
            if (matches.Length > 1)
                throw new MailboxException("Several attachments share this filename. Choose the zero-based index.");
            part = matches.FirstOrDefault();
        }
        if (part == null)
            throw new MailboxException("The selected attachment was not found.");
        string filename = Filename(part);
        string mediaType = part.ContentType.MimeType;
        using var buffer = new MemoryStream();
        if (part is MessagePart { Message: { } email })
            await email.WriteToAsync(buffer, token).ConfigureAwait(false);
        else if (part is MimePart { Content: { } content })
            await content.DecodeToAsync(buffer, token).ConfigureAwait(false);
        else
            throw new MailboxException("This message part has no downloadable content.");

        if (call.Get("save_path") is { } path)
        {
            if (path.EndsWith('/'))
                path += filename;
            // Use the workspace's no-overwrite move, including when a sender supplied the filename.
            string temporary = $"mail-download-{Guid.NewGuid():N}.tmp";
            await _workspace!.WriteBytesAsync(temporary, buffer.ToArray(), token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                _workspace.MoveFile(temporary, path);
            }
            catch
            {
                _workspace.DeleteFile(temporary);
                throw;
            }
            return new { filename, media_type = mediaType, size = buffer.Length, saved_path = path };
        }
        if (buffer.Length > 128 * 1024)
            throw new MailboxException("Choose a workspace save_path for attachments over 128 KiB.");
        return new { filename, media_type = mediaType, size = buffer.Length,
            data_base64 = Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length) };
    }

    private async Task<object> SendAsync(MailCall call, MimeMessage? original, CancellationToken token)
    {
        using var outgoing = new MimeMessage();
        outgoing.From.Add(MailboxAddress.Parse(_options.Address));
        outgoing.MessageId = MimeUtils.GenerateMessageId(_provider.Domain);
        var body = new TextPart("plain") { Text = call.Get("body") ?? "" };
        outgoing.Body = body;
        if (call.Name == "reply_message")
        {
            var targets = original!.ReplyTo.Count > 0 ? original.ReplyTo : original.From;
            var recipients = Addresses(targets);
            if (recipients.Length != 1)
                throw new MailboxException("The original email has no single reply address.");
            var from = Addresses(original.From);
            string? expected = call.Get("expected_recipient");
            if (expected == null && from.Length == 1)
                expected = from[0];
            if (!recipients[0].Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new MailboxException("Review the original Reply-To and supply the matching expected_recipient.");
            Add(outgoing.To, recipients);
            outgoing.Subject = Subject("Re:", original.Subject);
            if (!string.IsNullOrWhiteSpace(original.MessageId))
            {
                outgoing.InReplyTo = original.MessageId;
                foreach (string reference in original.References.TakeLast(63))
                    outgoing.References.Add(reference);
                outgoing.References.Add(original.MessageId);
            }
        }
        else
        {
            Add(outgoing.To, call.Many("to"));
            if (original != null)
            {
                outgoing.Subject = Subject("Fwd:", original.Subject);
                outgoing.Body = new Multipart("mixed")
                {
                    body,
                    new MessagePart("rfc822")
                    {
                        Message = original, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment)
                    }
                };
            }
            else
            {
                Add(outgoing.Cc, call.Many("cc"));
                Add(outgoing.Bcc, call.Many("bcc"));
                outgoing.Subject = call["subject"];
            }
        }
        if (outgoing.To.Count + outgoing.Cc.Count + outgoing.Bcc.Count > 100)
            throw new MailboxException("Choose at most 100 recipients.");

        await _transport.SendAsync(outgoing, token).ConfigureAwait(false);
        return new { sent = true, to = Addresses(outgoing.To), subject = outgoing.Subject,
            message_id = outgoing.MessageId, in_reply_to = outgoing.InReplyTo };

        static string Subject(string prefix, string? value)
        {
            string safe = Clip(value, 990).Replace('\r', ' ').Replace('\n', ' ');
            return safe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? safe : prefix + " " + safe;
        }

        static void Add(InternetAddressList list, string[] recipients)
        {
            foreach (var value in recipients)
            {
                if (!MailboxAddress.TryParse(value, out var mailbox) || value.Length > 254 || value != mailbox.Address ||
                    value.Count(c => c == '@') != 1 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                    Uri.CheckHostName(mailbox.Domain) != UriHostNameType.Dns)
                    throw new MailboxException("Supply recipients as individual bare email addresses.");
                list.Add(mailbox);
            }
        }
    }
}
