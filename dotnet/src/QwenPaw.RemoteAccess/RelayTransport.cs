using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

internal sealed record RelayLimits(int InputBytes = 16 * 1024 * 1024, int OutputBytes = 16 * 1024 * 1024,
    int Streams = 32, int Admissions = 4096, int LifetimeMs = 300_000, int WriteMs = 10_000, int HelloMs = 5_000);

internal static class RelayTransport
{
    internal static Task RunAsync(WebSocket socket,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<RemoteChatResponse?>> dispatch,
        CancellationToken ct) => RunAsync(socket, dispatch, ct, new RelayLimits());

    internal static async Task RunAsync(WebSocket socket,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<RemoteChatResponse?>> dispatch,
        CancellationToken ct, RelayLimits limits)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new Session(socket, dispatch, limits, lifetime);
        await session.RunAsync(ct);
    }

    private sealed class Request(string id, CancellationToken ct)
    {
        internal readonly string Id = id;
        internal readonly MemoryStream Input = new();
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly SemaphoreSlim Credits = new(8, 8);
        internal Task Worker = Task.CompletedTask;
        internal volatile bool Canceled;

        internal void Cancel()
        {
            Canceled = true;
            _ = Stop.CancelAsync();
        }
    }

    private sealed class Session(WebSocket socket,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<RemoteChatResponse?>> dispatch,
        RelayLimits limits, CancellationTokenSource lifetime)
    {
        private readonly CancellationToken _token = lifetime.Token;
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _writer = new(1, 1);
        private readonly Dictionary<string, Request> _active = new(StringComparer.Ordinal);
        private readonly HashSet<string> _streams = new(StringComparer.Ordinal);
        private readonly HashSet<string> _requests = new(StringComparer.Ordinal);
        private int _inputBytes;
        private volatile bool _writeFailed;

        internal async Task RunAsync(CancellationToken ct)
        {
            var heartbeat = HeartbeatAsync();
            try
            {
                await ReadAsync();
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
            finally
            {
                await lifetime.CancelAsync();
                Task[] workers;
                lock (_gate)
                    workers = _active.Values.Select(r => r.Worker).Append(heartbeat).ToArray();
                await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            ct.ThrowIfCancellationRequested();
            if (_writeFailed)
                throw new IOException("Relay socket write failed.");
        }

        private async Task HeartbeatAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(limits.HelloMs));
            do
            {
                await WriteAsync("hello", metadata: new { runs = Array.Empty<string>(), finished = Array.Empty<string>() });
            } while (await timer.WaitForNextTickAsync(_token));
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[RelayFrame.MaxWire];
            while (true)
            {
                int count = 0;
                WebSocketReceiveResult part;
                using var frame = CancellationTokenSource.CreateLinkedTokenSource(_token);
                bool started = false, binary = true;
                do
                {
                    if (count == buffer.Length)
                    {
                        await ErrorAsync("connection", "FRAME_TOO_LARGE");
                        return;
                    }
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count),
                        frame.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                        return;
                    if (!started && !part.EndOfMessage)
                    {
                        started = true;
                        frame.CancelAfter(TimeSpan.FromSeconds(30));
                    }
                    binary &= part.MessageType == WebSocketMessageType.Binary;
                    count += part.Count;
                } while (!part.EndOfMessage);
                if (!binary)
                {
                    await ErrorAsync("connection", "BINARY_REQUIRED");
                    continue;
                }

                RelayFrame message;
                try
                {
                    message = RelayFrame.Decode(buffer.AsMemory(0, count));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Framing is no longer trustworthy. Never dispatch a partially received request.
                    await ErrorAsync("connection", "INVALID_FRAME");
                    return;
                }
                if (message.Type == "ping")
                    await WriteAsync("pong");
                else if (message.Stream is { } stream)
                {
                    string? error;
                    lock (_gate)
                        error = Apply(stream, message);
                    if (error != null)
                        await ErrorAsync(stream, error);
                }
            }
        }

        private string? Apply(string stream, RelayFrame frame)
        {
            if (frame.Type == "open")
            {
                if (!frame.Supported)
                    return "UNSUPPORTED_OPERATION";
                // Keep both identities for the socket lifetime, even after cancellation or completion.
                if (_active.Count >= limits.Streams || _streams.Count >= limits.Admissions ||
                    _streams.Contains(stream) || _requests.Contains(frame.Request!))
                    return "STREAM_LIMIT";
                _streams.Add(stream);
                _requests.Add(frame.Request!);
                var added = new Request(frame.Request!, _token);
                _active.Add(stream, added);
                added.Stop.CancelAfter(limits.LifetimeMs);
                added.Worker = WorkAsync(stream, added);
                return null;
            }

            if (!_active.TryGetValue(stream, out var request) || request.Stop.IsCancellationRequested)
                return frame.Type is "cancel" or "window_update" or "error" ? null : "UNKNOWN_STREAM";
            if (frame.Request != null && request.Id != frame.Request)
            {
                if (frame.Type is "data" or "end" && !request.Ready.Task.IsCompleted)
                    request.Cancel();
                return "UNKNOWN_STREAM";
            }

            if (frame.Type is "cancel" or "error")
                request.Cancel();
            else if (frame.Type == "window_update")
            {
                if (request.Ready.Task.IsCompleted && request.Credits.CurrentCount < 8)
                    request.Credits.Release();
            }
            else if (request.Ready.Task.IsCompleted)
                return "UNKNOWN_STREAM";
            else if (frame.Type == "end")
                request.Ready.SetResult();
            else if (frame.Type == "data")
            {
                if (frame.Payload.Length > limits.InputBytes - _inputBytes)
                {
                    request.Cancel();
                    return "BODY_TOO_LARGE";
                }
                request.Input.Write(frame.Payload.Span);
                _inputBytes += frame.Payload.Length;
            }
            return null;
        }

        private async Task WorkAsync(string stream, Request request)
        {
            var token = request.Stop.Token;
            try
            {
                string? error;
                try
                {
                    await request.Ready.Task.WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    var response = RespondAsync(stream, request, token);
                    try
                    {
                        error = await response.WaitAsync(token);
                    }
                    finally
                    {
                        // Allow cooperative dispatchers to unwind without hanging socket shutdown indefinitely.
                        if (!response.IsCompleted)
                        {
                            await Task.WhenAny(response, Task.Delay(TimeSpan.FromSeconds(2)));
                            if (!response.IsCompleted)
                                _ = lifetime.CancelAsync();
                            _ = ObserveAsync(response);
                        }
                    }
                }
                catch (Exception)
                {
                    error = token.IsCancellationRequested ? "STREAM_TIMEOUT" : "OPERATION_FAILED";
                }

                if (error != null && !request.Canceled && !_token.IsCancellationRequested)
                    await ErrorAsync(stream, error);
            }
            finally
            {
                lock (_gate)
                {
                    _inputBytes -= (int)request.Input.Length;
                    _active.Remove(stream);
                }
                request.Input.Dispose();
                request.Stop.Dispose();
                request.Credits.Dispose();
            }
        }

        private static async Task ObserveAsync(Task task) =>
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        private async Task<string?> RespondAsync(string stream, Request request, CancellationToken token)
        {
            var input = request.Input.GetBuffer().AsMemory(0, (int)request.Input.Length);
            var result = await dispatch(request.Id, input, token);
            token.ThrowIfCancellationRequested();
            if (result == null)
                return "UNSUPPORTED_OPERATION";
            if (result.Status is < 100 or > 599 || !SafeHeader(result.ContentType) ||
                result.RunId != null && !SafeHeader(result.RunId) || result.Body == null)
                return "OPERATION_FAILED";
            var headers = new Dictionary<string, string>();
            if (result.RunId != null)
                headers["x-qwenpaw-run-id"] = result.RunId;
            var metadata = new { status = result.Status, content_type = result.ContentType, headers };
            await WriteAsync("result_meta", stream, request.Id, metadata, ct: token);

            int remaining = limits.OutputBytes;
            var chunks = result.ContentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase)
                ? RelayEvents.BatchAsync(result.Body, token) : result.Body;
            await foreach (var chunk in chunks.WithCancellation(token))
            {
                token.ThrowIfCancellationRequested();
                if (chunk.Length > remaining)
                    return "RESPONSE_TOO_LARGE";
                remaining -= chunk.Length;
                var rest = chunk;
                while (!rest.IsEmpty)
                {
                    int size = Math.Min(rest.Length, RelayFrame.MaxChunk);
                    await request.Credits.WaitAsync(token);
                    await WriteAsync("data", stream, body: rest[..size], ct: token);
                    rest = rest[size..];
                }
            }
            await WriteAsync("end", stream, ct: token);
            return null;
        }

        private static bool SafeHeader(string text) => !string.IsNullOrWhiteSpace(text) &&
            text.Length <= 1024 && !text.Any(char.IsControl);

        private Task ErrorAsync(string stream, string code) => WriteAsync("error", stream, metadata: new { code });

        private async Task WriteAsync(string type, string? stream = null, string? request = null,
            object? metadata = null, ReadOnlyMemory<byte> body = default, CancellationToken ct = default)
        {
            var wire = RelayFrame.Encode(type, stream, request, metadata, body);
            await _writer.WaitAsync(ct.CanBeCanceled ? ct : _token);
            try
            {
                ct.ThrowIfCancellationRequested();
                _token.ThrowIfCancellationRequested();
                // Canceling a stream must never tear down another stream's WebSocket send.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
                deadline.CancelAfter(limits.WriteMs);
                try
                {
                    await socket.SendAsync(new ArraySegment<byte>(wire), WebSocketMessageType.Binary, true,
                        deadline.Token);
                }
                catch (Exception)
                {
                    _writeFailed = true;
                    _ = lifetime.CancelAsync();
                    throw new OperationCanceledException(_token);
                }
            }
            finally
            {
                _writer.Release();
            }
        }
    }
}
