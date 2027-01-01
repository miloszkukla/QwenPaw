using System.Text;
using System.Text.Json;

namespace QwenPaw.CloudAgents;

/// <summary>Bounded SSE parsing, including split UTF-8, comments, multiple data lines and CR/LF boundaries.</summary>
internal sealed class EventStream
{
    private readonly byte[] _line = new byte[CloudWire.EventBytes];
    private readonly byte[] _event = new byte[CloudWire.EventBytes];
    private int _length;
    private int _size;
    private bool _first = true;
    private bool _cr;

    internal static async Task ReadAsync(HttpContent content, CloudResponse tracker, CancellationToken token)
    {
        if (content.Headers.ContentLength > CloudWire.ReplyBytes)
            throw CloudAgentException.Limit();
        using var input = await content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
        var parser = new EventStream();
        byte[] chunk = new byte[8192];
        int total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await input.ReadAsync(chunk, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            if (read == 0)
            {
                if (parser._length > 0) parser.Line(tracker);
                parser.Dispatch(tracker);
                return;
            }
            total += read;
            if (total > CloudWire.ReplyBytes)
                throw CloudAgentException.Limit();
            for (int i = 0; i < read; i++)
            {
                byte c = chunk[i];
                if (c == '\n' && parser._cr)
                {
                    parser._cr = false;
                    continue;
                }
                parser._cr = c == '\r';
                if (c is (byte)'\n' or (byte)'\r')
                {
                    token.ThrowIfCancellationRequested();
                    parser.Line(tracker);
                    if (tracker.Done) return;
                }
                else
                {
                    if (parser._length == parser._line.Length)
                        throw CloudAgentException.Limit();
                    parser._line[parser._length++] = c;
                }
            }
        }
    }

    private void Line(CloudResponse tracker)
    {
        ReadOnlySpan<byte> line = _line.AsSpan(0, _length);
        _length = 0;
        if (_first && line.StartsWith(Encoding.UTF8.Preamble))
            line = line[Encoding.UTF8.Preamble.Length..];
        _first = false;
        if (line.Length == 0)
        {
            Dispatch(tracker);
            return;
        }
        if (line[0] == ':') return;
        int split = line.IndexOf((byte)':');
        var key = split >= 0 ? line[..split] : line;
        var body = split >= 0 ? line[(split + 1)..] : [];
        if (body.Length > 0 && body[0] == ' ') body = body[1..];
        if (key.SequenceEqual("event"u8) && body.SequenceEqual("error"u8))
            throw CloudAgentException.Invalid();
        if (!key.SequenceEqual("data"u8)) return;
        int extra = _size > 0 ? 1 : 0;
        if (body.Length + _size + extra > _event.Length)
            throw CloudAgentException.Limit();
        if (extra != 0) _event[_size++] = (byte)'\n';
        body.CopyTo(_event.AsSpan(_size));
        _size += body.Length;
    }

    private void Dispatch(CloudResponse tracker)
    {
        if (_size == 0) return;
        var body = _event.AsSpan(0, _size);
        _size = 0;
        if (body.SequenceEqual("[DONE]"u8))
            tracker.Done = true;
        else
            tracker.Accept(CloudWire.Parse(body));
    }
}