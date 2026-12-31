using System.Buffers.Binary;
using System.Text.Json;

namespace QwenPaw.ComputerUse;

/// <summary>One authenticated helper connection bound to one desktop turn.</summary>
internal sealed class NativeProtocol(Stream stream, string sessionId, string turnId)
{
    private const int MaxFrame = 64 * 1024 * 1024;
    private const int Fresh = 0, Busy = 1, Ready = 2, Closed = 3;
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false };
    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = TimeProvider.System;
    private int _state;

    internal NativeProtocol(Stream stream, string sessionId, string turnId, TimeProvider clock)
        : this(stream, sessionId, turnId) => _clock = clock;

    internal Task HelloAsync(string capability, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(capability) || string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(turnId))
            throw new ComputerUseException("invalid_request");
        var parameters = JsonSerializer.SerializeToElement(new { capability, protocol_version = 2 });
        return RunAsync("hello", parameters, 5000, false, null, ct);
    }

    internal Task<JsonElement> RequestAsync(string method, JsonElement parameters, int deadlineMs,
        Func<NativeApproval, CancellationToken, ValueTask<bool>> approve, CancellationToken ct)
    {
        bool needsApproval = NativeMessages.RequiresApproval(method);
        if (parameters.ValueKind != JsonValueKind.Object || deadlineMs is < 1 or > 30_000 || approve == null)
            throw new ComputerUseException("invalid_request");
        return RunAsync(method, parameters, deadlineMs, needsApproval, approve, ct);
    }

    private async Task<JsonElement> RunAsync(string method, JsonElement parameters, int deadlineMs,
        bool needsApproval, Func<NativeApproval, CancellationToken, ValueTask<bool>>? approve, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool hello = method == "hello";
        int expected = hello ? Fresh : Ready;
        int previous = Interlocked.CompareExchange(ref _state, Busy, expected);
        if (previous != expected)
            throw new ComputerUseException(previous switch
            {
                Fresh => "authentication_failed",
                Closed => "runtime_disconnected",
                _ => "duplicate_request"
            });

        int next = Closed;
        try
        {
            string id = hello ? "hello" : Guid.NewGuid().ToString("N");
            if (_ids.Count >= 4096 || !_ids.Add(id))
                throw new ComputerUseException("duplicate_request");
            var meta = new
            {
                session_id = hello ? "" : sessionId,
                turn_id = hello ? "" : turnId,
                deadline_ms = deadlineMs
            };
            var request = new { request_id = id, method, @params = parameters, meta, protocol_version = 2 };
            var response = await TransferAsync(request, deadlineMs, ct);
            bool? allowed = null;
            while (response.TryGetProperty("method", out _))
            {
                if (hello)
                    throw NativeMessages.Invalid();
                string reverse = NativeMessages.ReverseId(response);
                NativeApproval app;
                try
                {
                    if (!needsApproval || allowed.HasValue || !_ids.Add(reverse))
                        throw NativeMessages.Invalid();
                    app = NativeMessages.Approval(response, reverse, sessionId, turnId, deadlineMs);
                }
                catch (ComputerUseException)
                {
                    // A helper waiting for a decision must not be left blocked on a rejected request.
                    await TransferAsync(Decision(reverse, false), Math.Min(1000, deadlineMs), ct, read: false);
                    throw;
                }

                allowed = await DecideAsync(app, approve!, ct);
                // The native helper blocks while the host decides. Resume with a fresh machine deadline.
                response = await TransferAsync(Decision(reverse, allowed.Value), deadlineMs, ct);
            }

            ct.ThrowIfCancellationRequested();
            var error = NativeMessages.Response(response, id, out var result);
            if (error != null)
            {
                if (allowed == false && error != "app_denied")
                    throw NativeMessages.Invalid();
                if (!hello && error is not ("authentication_failed" or "protocol_mismatch" or
                    "runtime_disconnected" or "runtime_unavailable"))
                    next = Ready;
                throw new ComputerUseException(error);
            }
            if (needsApproval && allowed != true)
                throw NativeMessages.Invalid();
            if (hello)
                NativeMessages.Version(result);
            next = Ready;
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (ComputerUseException) { throw; }
        catch (Exception)
        {
            throw NativeMessages.Invalid();
        }
        finally
        {
            if (next == Closed)
            {
                // A canceled write or unread response leaves the stream unsafe for subsequent operations.
                try { stream.Dispose(); }
                catch { }
            }
            Volatile.Write(ref _state, next);
        }
    }

    private static object Decision(string id, bool allowed) => new
    {
        request_id = id,
        result = new { decision = allowed ? "allow" : "deny", source = "host" },
        protocol_version = 2
    };

    private async Task<bool> DecideAsync(NativeApproval app,
        Func<NativeApproval, CancellationToken, ValueTask<bool>> approve, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5), _clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var token = lifetime.Token;
        try
        {
            var decision = Task.Run(async () => await approve(app, token), token);
            bool allowed = await decision.WaitAsync(token);
            return allowed && !token.IsCancellationRequested;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task<JsonElement> TransferAsync(object message, int deadlineMs, CancellationToken ct, bool read = true)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(deadlineMs), _clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var token = lifetime.Token;
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > MaxFrame)
            throw new ComputerUseException("frame_too_large");

        try
        {
            token.ThrowIfCancellationRequested();
            var response = await ExchangeAsync(payload, read, token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return response;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested)
                throw new ComputerUseException("request_timeout");
            if (ex is InvalidDataException or JsonException or System.Text.DecoderFallbackException)
                throw NativeMessages.Invalid();
            throw new ComputerUseException("runtime_disconnected");
        }
    }

    private async Task<JsonElement> ExchangeAsync(byte[] payload, bool read, CancellationToken ct)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct);
        ct.ThrowIfCancellationRequested();
        await stream.WriteAsync(payload, ct);
        ct.ThrowIfCancellationRequested();
        await stream.FlushAsync(ct);
        if (!read)
            return default;

        await stream.ReadExactlyAsync(header, ct);
        ct.ThrowIfCancellationRequested();
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrame)
            throw new InvalidDataException();
        byte[] body = GC.AllocateUninitializedArray<byte>(length);
        await stream.ReadExactlyAsync(body, ct);
        ct.ThrowIfCancellationRequested();
        // JsonElement can defer string decoding. Reject invalid UTF-8 even in unexamined result fields.
        _ = Utf8.GetCharCount(body);
        var response = JsonSerializer.Deserialize<JsonElement>(body, Json);
        if (response.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException();
        return response;
    }
}
