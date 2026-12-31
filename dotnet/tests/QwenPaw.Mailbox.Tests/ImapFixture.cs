using System.Text;

namespace QwenPaw.Mailbox.Tests;

internal sealed partial class MailFixture
{
    private readonly List<string> _folders = ["INBOX", "Sent", "Archive", "Trash"];
    private string Capabilities => "IMAP4rev1 ID" + (Move ? " MOVE" : "") + (UidPlus ? " UIDPLUS" : "") +
        (Idling ? " IDLE" : "");

    private async Task ImapAsync(StreamReader reader, StreamWriter writer)
    {
        await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] fixture");
        string folder = "INBOX";
        while (await reader.ReadLineAsync(Token) is { } line)
        {
            string tag = line.Split(' ')[0];
            string command = line[(tag.Length + 1)..];
            Commands.Enqueue(command.StartsWith("LOGIN ") ? "LOGIN" : command);
            string result = "OK completed";
            uint uid = folder == "Sent" ? Uid + 1 : Uid;
            switch (command.Split(' ')[0])
            {
                case "CAPABILITY":
                    await writer.WriteLineAsync("* CAPABILITY " + Capabilities);
                    break;
                case "LOGIN":
                    result = command.Contains(Credential, StringComparison.Ordinal)
                        ? "OK [CAPABILITY " + Capabilities + "] welcome" : "NO " + Credential;
                    break;
                case "ID":
                    await writer.WriteLineAsync("* ID NIL");
                    break;
                case "LIST":
                    if (command.EndsWith("\"\" \"\"", StringComparison.Ordinal))
                        await writer.WriteLineAsync("* LIST (\\Noselect) \"/\" \"\"");
                    else
                    {
                        foreach (var name in _folders)
                        {
                            if (!command.Contains('*') && !command.Contains('%') && !command.Contains(name))
                                continue;
                            string flags = name is "Sent" or "Trash" ? "\\" + name : "";
                            await writer.WriteLineAsync($"* LIST ({flags}) \"/\" \"{name}\"");
                        }
                    }
                    break;
                case "EXAMINE" or "SELECT":
                    folder = command.Split(' ')[1].Trim('"');
                    int count = Empty ? 0 : 1;
                    uint next = Empty ? 1 : (folder == "Sent" ? Uid + 2 : Uid + 1);
                    await writer.WriteLineAsync("* FLAGS (\\Seen \\Deleted \\Flagged)");
                    await writer.WriteLineAsync($"* {count} EXISTS\r\n* 0 RECENT");
                    await writer.WriteLineAsync($"* OK [UIDVALIDITY {UidValidity}] valid\r\n* OK [UIDNEXT {next}] next");
                    await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Deleted \\Flagged)] flags");
                    result = command.StartsWith("SELECT") ? "OK [READ-WRITE] selected" : "OK [READ-ONLY] selected";
                    break;
                case "UID" when command.StartsWith("UID SEARCH"):
                    await writer.WriteLineAsync(Empty ? "* SEARCH" : $"* SEARCH {uid}");
                    break;
                case "UID" when command.StartsWith("UID COPY") || command.StartsWith("UID MOVE"):
                    result = RejectCopy ? "NO cannot copy" : $"OK [COPYUID 8 {uid} 99] success";
                    break;
                case "UID" when command.StartsWith("UID EXPUNGE"):
                    await writer.WriteLineAsync("* 1 EXPUNGE");
                    break;
                case "CREATE":
                    _folders.Add(command[7..].Trim('"'));
                    break;
                case "APPEND":
                    int length = int.Parse(command[(command.LastIndexOf('{') + 1)..].TrimEnd('}', '+'));
                    if (!command.EndsWith("+}", StringComparison.Ordinal))
                        await writer.WriteLineAsync("+ Continue");
                    var buffer = new char[length];
                    Assert.Equal(length, await reader.ReadBlockAsync(buffer.AsMemory(), Token));
                    Assert.Contains("Subject: Budget", new string(buffer));
                    Assert.Equal("", await reader.ReadLineAsync(Token));
                    break;
                case "UID" when command.StartsWith("UID STORE"):
                case "NOOP" or "UNSELECT":
                    break;
                case "UID" when command.StartsWith("UID FETCH"):
                case "FETCH":
                    if (!Empty)
                        await FetchAsync(writer, command, folder, uid);
                    break;
                case "IDLE":
                    await writer.WriteLineAsync("+ idling");
                    Empty = false;
                    Uid++;
                    await writer.WriteLineAsync("* 1 EXISTS");
                    Assert.Equal("DONE", await reader.ReadLineAsync(Token));
                    break;
                case "LOGOUT":
                    await writer.WriteLineAsync("* BYE logout\r\n" + tag + " OK terminated");
                    return;
                default:
                    result = "BAD unexpected command";
                    break;
            }
            await writer.WriteLineAsync(tag + " " + result);
        }
    }

    private async Task FetchAsync(StreamWriter writer, string command, string folder, uint uid)
    {
        if (command.Contains("BODY.PEEK[]", StringComparison.OrdinalIgnoreCase))
        {
            var raw = Message();
            await writer.WriteLineAsync($"* 1 FETCH (UID {uid} BODY[]<0> {{{Encoding.UTF8.GetByteCount(raw)}}}\r\n{raw})");
            return;
        }
        bool sent = folder == "Sent";
        string flags = sent ? "\\Seen" : "\\Flagged";
        string data = $"* 1 FETCH (UID {uid} FLAGS ({flags}) INTERNALDATE \"01-Sep-2026 10:00:00 +0000\"";
        if (command.Contains("ENVELOPE"))
        {
            const string amy = "((\"Amy\" NIL \"amy\" \"example.org\"))";
            const string self = "((NIL NIL \"fixture\" \"gmail.com\"))";
            string sender = sent ? self : amy;
            string recipient = sent ? amy : self;
            string date = sent ? "01 Sep 2026 12:00:00 +0000" : "01 Sep 2026 10:00:00 +0000";
            string subject = sent ? "Re: Budget" : "Budget";
            string ids = sent ? "\"<first@example.org>\" \"<reply@gmail.com>\"" : "NIL \"<first@example.org>\"";
            data += $" ENVELOPE (\"{date}\" \"{subject}\" {sender} {sender} {sender} {recipient} NIL NIL {ids})" +
                " RFC822.SIZE 256 BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" 12 1)";
        }
        await writer.WriteLineAsync(data + ")");
    }

    private string Message() =>
        "Received: from sender.invalid by mx.google.com with ESMTP id abcd; 01 Sep 2026 10:00:00 +0000\r\n" +
        $"Authentication-Results: mx.google.com; {Authentication}\r\n" +
        "From: Amy <amy@example.org>\r\nTo: fixture@gmail.com\r\n" +
        $"Reply-To: {ReplyTo}\r\n" +
        "Date: 01 Sep 2026 10:00:00 +0000\r\nSubject: Budget\r\nMessage-ID: <first@example.org>\r\n" +
        "References: <root@example.org>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=testA\r\n\r\n" +
        "--testA\r\nContent-Type: text/plain; charset=UTF-8\r\n\r\nFixture text.\r\n" +
        "--testA\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: base64\r\n" +
        "Content-Disposition: attachment; filename=\"notes.bin\"\r\n\r\nAQID\r\n--testA--\r\n";
}
