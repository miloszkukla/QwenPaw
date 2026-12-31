using System.Collections.Concurrent;
using System.Text.Json;

namespace QwenPaw.Acp;

/// <summary>One full-duplex ACP v1 connection. The reader stays available during turns and permission requests.</summary>
internal sealed class RpcPeer(Stream input, Stream output,
    Func<string, JsonElement, bool, CancellationToken, Task<object?>> dispatch)
{
    internal const int MaximumFrameBytes = 32 * 1024 * 1024;
    private readonly CancellationTokenSource _closed = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly Dictionary<string, Task> _requests = [];
    private readonly SemaphoreSlim _writer = new(1, 1);
    private long _sequence;

    internal async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed.IsCancellationRequested)
            throw new EndOfStreamException("The ACP connection is closed.");
        long id = Interlocked.Increment(ref _sequence);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.TryAdd(id, completion);
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token).ConfigureAwait(false);
            return await completion.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    internal Task NotifyAsync(string method, object parameters, CancellationToken token) =>
        WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, token);

    private Task ErrorAsync(object? id, int code, string message) =>
        WriteAsync(new { jsonrpc = "2.0", id, error = new { code, message } }, _closed.Token);

    private async Task WriteAsync(object frame, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > MaximumFrameBytes)
            throw new AcpException(-32602, "The ACP message exceeds the frame limit.");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, token);
        await _writer.WaitAsync(waiting.Token).ConfigureAwait(false);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            // The caller can cancel before a frame starts. Only connection loss can interrupt a frame.
            await output.WriteAsync(bytes, _closed.Token).ConfigureAwait(false);
            await output.WriteAsync("\n"u8.ToArray(), _closed.Token).ConfigureAwait(false);
            await output.FlushAsync(_closed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            await _closed.CancelAsync().ConfigureAwait(false);
            throw new EndOfStreamException("The ACP output closed.");
        }
        finally
        {
            _writer.Release();
        }
    }

    internal Task CloseAsync() => _closed.CancelAsync();

    internal async Task RunAsync(CancellationToken token)
    {
        using var registration = token.Register(() => _ = _closed.CancelAsync());
        var buffer = new byte[16384];
        using var frame = new MemoryStream();
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                var count = await input.ReadAsync(buffer, _closed.Token).AsTask().WaitAsync(_closed.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                int offset = 0;
                while (offset < count)
                {
                    int end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                    int length = (end == -1 ? count : end) - offset;
                    if (frame.Length + length > MaximumFrameBytes)
                        throw new InvalidDataException("The ACP peer exceeded the frame size limit.");
                    frame.Write(buffer, offset, length);
                    if (end == -1)
                        break;
                    offset = end + 1;
                    if (frame.Length != 0)
                        await ReceiveAsync(frame.GetBuffer().AsMemory(0, (int)frame.Length)).ConfigureAwait(false);
                    frame.SetLength(0);
                }
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        finally
        {
            await _closed.CancelAsync().ConfigureAwait(false);
            foreach (var request in _pending.Values)
                request.TrySetException(new EndOfStreamException("The ACP peer disconnected."));
            try
            {
                await Task.WhenAll(_requests.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException) { }
        }
    }

    private async Task ReceiveAsync(ReadOnlyMemory<byte> data)
    {
        JsonElement packet;
        try
        {
            packet = JsonElement.Parse(data.Span, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            await ErrorAsync(null, -32700, "Invalid JSON.").ConfigureAwait(false);
            return;
        }

        var id = packet.Field("id");
        var method = packet.Text("method");
        if (packet.Text("jsonrpc") != "2.0")
        {
            await ErrorAsync(null, -32600, "Invalid JSON-RPC request.").ConfigureAwait(false);
            return;
        }
        if (method == null && (packet.Field("result").ValueKind != JsonValueKind.Undefined ||
                               packet.Field("error").ValueKind != JsonValueKind.Undefined))
        {
            if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) &&
                _pending.TryRemove(number, out var completion))
            {
                if (packet.Field("error") is { ValueKind: not JsonValueKind.Undefined } error)
                {
                    int code = error.Field("code") is { ValueKind: JsonValueKind.Number } value &&
                        value.TryGetInt32(out var parsed) ? parsed : -32603;
                    completion.TrySetException(new AcpException(code, $"The ACP peer returned error {code}."));
                }
                else
                    completion.TrySetResult(packet.Field("result"));
            }
            return;
        }

        bool notification = id.ValueKind == JsonValueKind.Undefined;
        if (string.IsNullOrEmpty(method) || method.Length > 256 || !notification &&
            (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || id.GetRawText().Length > 1024))
        {
            await ErrorAsync(null, -32600, "Invalid JSON-RPC request.").ConfigureAwait(false);
            return;
        }
        var parameters = packet.Field("params");
        if (notification)
        {
            // Notification handlers only deliver ordered updates or signal cancellation.
            await DispatchAsync(method, parameters, id, true).ConfigureAwait(false);
            return;
        }

        foreach (var old in _requests.Where(kv => kv.Value.IsCompleted).Select(kv => kv.Key).ToArray())
            _requests.Remove(old);
        var key = id.GetRawText();
        if (_requests.Count >= 64 || _requests.ContainsKey(key))
        {
            await ErrorAsync(id, -32600, "Too many requests or duplicate ID.").ConfigureAwait(false);
            return;
        }
        _requests[key] = DispatchAsync(method, parameters, id, false);
    }

    private async Task DispatchAsync(string method, JsonElement parameters, JsonElement id, bool notification)
    {
        try
        {
            var result = await dispatch(method, parameters, notification, _closed.Token).ConfigureAwait(false);
            if (!notification)
                await WriteAsync(new { jsonrpc = "2.0", id, result }, _closed.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (notification || _closed.IsCancellationRequested)
                return;
            var failure = ex as AcpException ?? new AcpException(-32603, "The ACP operation failed.");
            await ErrorAsync(id, failure.Code, failure.Message).ConfigureAwait(false);
        }
    }
}
