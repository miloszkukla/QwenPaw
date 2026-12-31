using System.Buffers;
using System.IO.Pipelines;
using System.Text;

namespace QwenPaw.Telephony;

// Deliberately narrow SIP/TCP framing for a trusted local gateway. No compact or folded headers.
internal sealed class SipPacket
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    internal string Method { get; }
    internal int Status { get; }
    internal string RequestUri { get; }
    internal string CallId => this["Call-ID"];
    internal string Via => this["Via"];
    internal string Branch { get; }
    internal int Sequence { get; }
    internal string From { get; }
    internal string To { get; }
    internal string FromTag { get; }
    internal string ToTag { get; }
    internal byte[] Body { get; private set; } = [];
    internal string this[string key] => _headers.GetValueOrDefault(key, "");

    private static InvalidDataException Invalid() => new("Invalid SIP framing or gateway header.");
    private static bool Token(string value) => value.Length is > 0 and <= 256 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "-_.!%*+\u0060'~@".Contains(c));

    private static (string Uri, string Tag) Address(string address)
    {
        int open = address.IndexOf('<'), close = address.IndexOf('>');
        if (open < 0 || close <= open + 1) throw Invalid();
        string uri = address[(open + 1)..close];
        if (!uri.StartsWith("sip:", StringComparison.Ordinal) || uri.Length > 512 ||
            !uri[4..].Contains('@') || uri.Any(c => char.IsWhiteSpace(c) || "<>?,;\"".Contains(c)))
            throw Invalid();
        string rest = address[(close + 1)..].Trim();
        if (rest.Length == 0) return (uri, "");
        if (!rest.StartsWith(";tag=", StringComparison.OrdinalIgnoreCase) || !Token(rest[5..]))
            throw Invalid();
        return (uri, rest[5..]);
    }

    private SipPacket(byte[] header)
    {
        if (header.Any(b => b > 126 || b < 32 && b != 13 && b != 10)) throw Invalid();
        var lines = Encoding.ASCII.GetString(header).Split("\r\n");
        if (lines.Length is < 2 or > 64 || lines.Any(line => line.Contains('\r') || line.Contains('\n')))
            throw Invalid();
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon < 1 || !Token(line[..colon]) || !_headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
                throw Invalid();
        }
        if (_headers.Keys.Any(key => key.Length == 1) || !Token(CallId) ||
            !Via.StartsWith("SIP/2.0/TCP ", StringComparison.OrdinalIgnoreCase) || Via.Contains(','))
            throw Invalid();
        string[] branches = Via.Split(';').Where(x => x.StartsWith("branch=", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (branches.Length != 1 || !Token(Branch = branches[0][7..]) ||
            !Branch.StartsWith("z9hG4bK", StringComparison.Ordinal))
            throw Invalid();
        (From, FromTag) = Address(this["From"]);
        (To, ToTag) = Address(this["To"]);
        var cseq = this["CSeq"].Split(' ');
        if (FromTag == "" || cseq.Length != 2 || !cseq[0].All(char.IsAsciiDigit) ||
            !int.TryParse(cseq[0], out int sequence) || sequence < 1 || !Token(cseq[1]))
            throw Invalid();
        Method = cseq[1];
        Sequence = sequence;
        var start = lines[0].Split(' ', 3);
        if (start.Length != 3) throw Invalid();
        if (start[0] == "SIP/2.0")
        {
            if (start[1].Length != 3 || !int.TryParse(start[1], out int status) || status is < 100 or > 699)
                throw Invalid();
            Status = status;
            RequestUri = "";
        }
        else
        {
            if (start[0] != Method || start[2] != "SIP/2.0" || !start[1].StartsWith("sip:", StringComparison.Ordinal))
                throw Invalid();
            RequestUri = start[1];
        }
    }

    internal static async Task<SipPacket?> ReadAsync(PipeReader input, CancellationToken ct)
    {
        while (true)
        {
            var result = await input.ReadAsync(ct);
            var buffer = result.Buffer;
            if (result.IsCompleted && buffer.IsEmpty)
            {
                input.AdvanceTo(buffer.End);
                return null;
            }
            var reader = new SequenceReader<byte>(buffer);
            if (reader.TryReadTo(out ReadOnlySequence<byte> head, "\r\n\r\n"u8, true))
            {
                if (head.Length > 16384) throw Invalid();
                var packet = new SipPacket(head.ToArray());
                var length = packet["Content-Length"];
                if (!length.All(char.IsAsciiDigit) || !int.TryParse(length, out int size) || size > 65536)
                    throw Invalid();
                if (reader.Remaining >= size)
                {
                    packet.Body = buffer.Slice(reader.Position, size).ToArray();
                    input.AdvanceTo(buffer.GetPosition(size, reader.Position));
                    return packet;
                }
            }
            else if (buffer.Length > 16387) throw Invalid();
            if (result.IsCompleted) throw Invalid();
            input.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    internal byte[] Response(int code, string reason, string tag, string? sdp = null, int port = 0)
    {
        var to = this["To"] + (ToTag == "" ? ";tag=" + tag : "");
        var text = $"SIP/2.0 {code} {reason}\r\nVia: {Via}\r\nFrom: {this["From"]}\r\nTo: {to}\r\n" +
            $"Call-ID: {CallId}\r\nCSeq: {this["CSeq"]}\r\n";
        if (code == 401) text += "WWW-Authenticate: Bearer realm=\"QwenPaw\"\r\n";
        if (sdp != null)
            text += $"Contact: <sip:paw@127.0.0.1:{port};transport=tcp>\r\nContent-Type: application/sdp\r\n";
        return Utf8.GetBytes($"{text}Content-Length: {sdp?.Length ?? 0}\r\n\r\n{sdp}");
    }

    internal static byte[] Reply(string sender, string recipient, int port, string id, string text)
    {
        int size = Utf8.GetByteCount(text);
        if (size > 65536) throw new ArgumentOutOfRangeException(nameof(text));
        return Utf8.GetBytes($"MESSAGE {recipient} SIP/2.0\r\nVia: SIP/2.0/TCP 127.0.0.1:{port};branch=z9hG4bK{id}\r\n" +
            $"From: <{sender}>;tag={id}\r\nTo: <{recipient}>\r\nCall-ID: {id}\r\nCSeq: 1 MESSAGE\r\n" +
            $"Max-Forwards: 70\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {size}\r\n\r\n{text}");
    }
}
