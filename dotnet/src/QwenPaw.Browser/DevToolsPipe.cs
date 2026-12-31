using System.Collections.Concurrent;
using System.Text.Json;

namespace QwenPaw.Browser;

internal sealed class BrowserException(string message) : Exception(message);

/// <summary>Chromium's private, NUL-delimited JSON transport. No debugging server or profile discovery.</summary>
internal sealed class DevToolsPipe : IAsyncDisposable
{
    private readonly ChromiumProcess process;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly Task reader;
    private long identity;
    internal Func<string, string?, JsonElement, Task>? Notification { get; set; }
    internal bool Closed => stop.IsCancellationRequested || process.Exited;

    internal DevToolsPipe(BrowserPolicy policy)
    {
        process = ChromiumProcess.Launch(policy);
        reader = Task.Run(ReadAsync);
    }

    private async Task WriteAsync(long id, string method, object? parameters, string? sessionId, CancellationToken token)
    {
        object envelope = sessionId == null
            ? new { id, method, @params = parameters ?? new { } }
            : new { id, method, @params = parameters ?? new { }, sessionId };
        byte[] frame = JsonSerializer.SerializeToUtf8Bytes(envelope);
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await process.Commands.WriteAsync(frame, token).ConfigureAwait(false);
            await process.Commands.WriteAsync(new byte[1], token).ConfigureAwait(false);
            await process.Commands.FlushAsync(token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    // Notification callbacks may only post, never wait for the next frame from inside the reader.
    internal Task PostAsync(string method, object parameters, string? sessionId = null) =>
        WriteAsync(Interlocked.Increment(ref identity), method, parameters, sessionId, stop.Token);

    internal async Task<JsonElement> SendAsync(string method, object? parameters, string? sessionId, CancellationToken token)
    {
        long id = Interlocked.Increment(ref identity);
        TaskCompletionSource<JsonElement> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Closed)
                throw new IOException("Chromium exited. Check the browser installation and sandbox.");
            await WriteAsync(id, method, parameters, sessionId, token).ConfigureAwait(false);
            JsonElement response = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            if (!response.TryGetProperty("result", out var result))
                throw new BrowserException($"Chromium rejected {method}. Refresh the snapshot and try again.");
            return result;
        }
        finally { pending.TryRemove(id, out _); }
    }

    private async Task ReadAsync()
    {
        byte[] buffer = new byte[32 * 1024];
        using var frame = new MemoryStream();
        try
        {
            while (true)
            {
                int read = await process.Responses.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                if (read == 0) break;
                int start = 0;
                while (start < read)
                {
                    int end = Array.IndexOf<byte>(buffer, 0, start, read - start);
                    int length = (end == -1 ? read : end) - start;
                    if (frame.Length + length > 16 * 1024 * 1024)
                        throw new IOException("A browser response exceeded its limit.");
                    frame.Write(buffer, start, length);
                    if (end == -1) break;
                    start = end + 1;
                    if (frame.Length == 0) continue;
                    using JsonDocument document = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
                    var message = document.RootElement;
                    if (message.TryGetProperty("id", out var id))
                    {
                        if (pending.TryGetValue(id.GetInt64(), out var reply))
                            reply.TrySetResult(message.Clone());
                    }
                    else if (Notification is { } notify && message.TryGetProperty("method", out var method))
                    {
                        await notify(method.GetString()!, message.TryGetProperty("sessionId", out var session)
                            ? session.GetString() : null, message.GetProperty("params")).ConfigureAwait(false);
                    }
                    frame.SetLength(0);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or JsonException) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var reply in pending.Values)
                reply.TrySetException(new IOException("The private connection to Chromium closed."));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!Closed)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            try
            {
                await SendAsync("Browser.close", null, null, timeout.Token).ConfigureAwait(false);
                await reader.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BrowserException or IOException or OperationCanceledException) { }
        }
        await stop.CancelAsync().ConfigureAwait(false);
        await process.DisposeAsync().ConfigureAwait(false);
        await reader.ConfigureAwait(false);
        writer.Dispose();
        stop.Dispose();
    }
}
