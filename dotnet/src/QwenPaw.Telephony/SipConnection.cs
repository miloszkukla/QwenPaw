using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

internal sealed class SipConnection(SipChannel owner, IChannelHandler handler, int port, Stream input,
    Stream output, Func<int, ISipMedia> openMedia)
{
    private sealed record Pending(string From, string To, TaskCompletionSource<int> Receipt);
    private sealed record Active(SipDialog Dialog, Task Completion);
    private readonly Dictionary<string, Active> _dialogs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Pending> _pending = [];
    private readonly Dictionary<string, byte[]> _responses = [];
    private readonly Queue<string> _order = [];
    private readonly Queue<ChannelTarget> _routes = [];
    private readonly Channel<IncomingMessage> _inbox = Channel.CreateBounded<IncomingMessage>(32);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private CancellationToken _token;

    internal async Task RunAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _token = lifetime.Token;
        var dispatch = DispatchAsync();
        var reader = ReadAsync();
        try
        {
            var completed = await Task.WhenAny(reader, dispatch);
            await completed;
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(reader, dispatch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            foreach (var target in _routes) owner.Revoke(target);
            await Task.WhenAll(_dialogs.Values.Select(d => d.Completion))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task DispatchAsync()
    {
        await foreach (var message in _inbox.Reader.ReadAllAsync(_token))
        {
            _token.ThrowIfCancellationRequested();
            await handler.HandleAsync(message, _token);
        }
    }

    private async Task ReadAsync()
    {
        var reader = PipeReader.Create(input, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            bool authenticated = false;
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
                deadline.CancelAfter(authenticated ? TimeSpan.FromHours(1) : TimeSpan.FromSeconds(15));
                var request = await SipPacket.ReadAsync(reader, deadline.Token);
                if (request == null) return;
                if (request.Status != 0)
                {
                    if (authenticated && request.Status >= 200 && request.Method == "MESSAGE" &&
                        request.Sequence == 1 && request.Branch == "z9hG4bK" + request.CallId &&
                        request.FromTag == request.CallId && _pending.TryGetValue(request.CallId, out var pending) &&
                        pending.From == request.From && pending.To == request.To)
                        pending.Receipt.TrySetResult(request.Status);
                    continue;
                }

                string tag = Guid.NewGuid().ToString("N");
                if (!owner.Authenticated(request["Authorization"]))
                {
                    if (request.Method != "ACK") await WriteAsync(request.Response(401, "Unauthorized", tag), _token);
                    return;
                }
                authenticated = true;
                if (!owner.Access.Accepts(request.From, request.To))
                {
                    if (request.Method != "ACK") await WriteAsync(request.Response(403, "Forbidden", tag), _token);
                    continue;
                }
                foreach (var (id, dialog) in _dialogs.Where(pair => pair.Value.Completion.IsCompleted).ToArray())
                {
                    _dialogs.Remove(id);
                    await dialog.Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                if (request.Method == "ACK")
                {
                    if (_dialogs.TryGetValue(request.CallId, out var existing)) existing.Dialog.Acknowledge(request);
                    continue;
                }

                string transaction = string.Join('\n', request.Branch, request.Method, request.CallId,
                    request["CSeq"], request["From"], request["To"], request.RequestUri);
                if (!_responses.TryGetValue(transaction, out var response))
                {
                    response = Handle(request, tag);
                    _responses.Add(transaction, response);
                    _order.Enqueue(transaction);
                    if (_order.Count > 128) _responses.Remove(_order.Dequeue());
                }
                await WriteAsync(response, _token);
            }
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    private byte[] Handle(SipPacket request, string tag)
    {
        byte[] Reply(int code, string reason) => request.Response(code, reason, tag);
        if (request.Method is "INVITE" or "MESSAGE" &&
            (request.ToTag != "" || request.RequestUri != request.To))
            return Reply(481, "Call Does Not Exist");
        if (request.Method == "MESSAGE")
        {
            string type = request["Content-Type"];
            if (!type.Equals("text/plain", StringComparison.OrdinalIgnoreCase) &&
                !type.Equals("text/plain; charset=utf-8", StringComparison.OrdinalIgnoreCase))
                return Reply(415, "Unsupported Media Type");
            string text;
            try { text = SipPacket.Utf8.GetString(request.Body); }
            catch (DecoderFallbackException) { return Reply(400, "Bad Request"); }
            if (string.IsNullOrWhiteSpace(text)) return Reply(400, "Bad Request");
            string from = request.From, to = request.To;
            var target = owner.Bind(to, (answer, ct) => MessageAsync(to, from, answer, ct));
            var message = new IncomingMessage("sip", request.CallId + ":" + request.Sequence, from,
                "sip:message:" + to, target, text, false);
            if (!_inbox.Writer.TryWrite(message))
            {
                owner.Revoke(target);
                return Reply(503, "Service Unavailable");
            }
            _routes.Enqueue(target);
            if (_routes.Count > 128) owner.Revoke(_routes.Dequeue());
            return Reply(202, "Accepted");
        }
        if (request.Method == "INVITE")
        {
            if (owner.Speech == null) return Reply(488, "Not Acceptable Here");
            if (!request["Content-Type"].Equals("application/sdp", StringComparison.OrdinalIgnoreCase))
                return Reply(415, "Unsupported Media Type");
            if (request.Body.Any(b => b > 127) ||
                SipAudio.Offer(Encoding.ASCII.GetString(request.Body)) is not { } remote)
                return Reply(488, "Not Acceptable Here");
            if (_dialogs.Count >= 4 || _dialogs.ContainsKey(request.CallId) || !owner.Reserve(request.CallId))
                return Reply(486, "Busy Here");
            ISipMedia media;
            try { media = openMedia(remote); }
            catch
            {
                owner.Release(request.CallId);
                return Reply(503, "Service Unavailable");
            }
            var response = request.Response(200, "OK", tag, SipAudio.Answer(media.Port), port);
            var dialog = new SipDialog(owner, handler, request, tag, media, _token);
            _dialogs.Add(request.CallId, new(dialog, dialog.RunAsync(ct => WriteAsync(response, ct))));
            return response;
        }
        if (request.Method == "BYE" && _dialogs.TryGetValue(request.CallId, out var active) &&
            active.Dialog.CanEnd(request))
        {
            active.Dialog.End();
            return Reply(200, "OK");
        }
        // INVITE decisions are immediate. A later CANCEL cannot tear down a confirmed dialog.
        if (request.Method is "CANCEL" or "BYE") return Reply(481, "Call Does Not Exist");
        return Reply(501, "Not Implemented");
    }

    private async Task<string> MessageAsync(string from, string to, string text, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        string id = Guid.NewGuid().ToString("N");
        var pending = new Pending(from, to, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_pending.TryAdd(id, pending)) throw new InvalidOperationException("Duplicate SIP transaction.");
        try
        {
            await WriteAsync(SipPacket.Reply(from, to, port, id, text), timeout.Token);
            int status = await pending.Receipt.Task.WaitAsync(timeout.Token);
            if (status >= 300) throw new IOException("SIP gateway rejected the message.");
            return id;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("SIP delivery status is unknown.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteAsync(byte[] frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await _writer.WaitAsync(timeout.Token);
        try
        {
            await output.WriteAsync(frame, timeout.Token);
            await output.FlushAsync(timeout.Token);
        }
        finally
        {
            _writer.Release();
        }
    }
}
