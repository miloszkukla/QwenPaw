using System.Net;
using System.Net.Http.Headers;

namespace QwenPaw.Decisions;

/// <summary>One opt-in Piccolo endpoint or a host-owned SystemOne transport. No chat fallback.</summary>
public sealed partial class DecisionClient : IDisposable
{
    private readonly DecisionTransport? _transport;
    private readonly HttpClient? _http;
    private readonly Uri? _endpoint;
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    public DecisionOptions Options { get; }

    public DecisionClient(DecisionOptions options, DecisionTransport? transport = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options.Validate();
        _lifetime = _stop.Token;
        _endpoint = Options.Endpoint();
        _transport = transport;
        if (_endpoint != null && transport == null)
        {
            _http = new(new SocketsHttpHandler
            {
                UseCookies = false,
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                MaxResponseHeadersLength = 16,
                MaxResponseDrainSize = 0
            }) { Timeout = Timeout.InfiniteTimeSpan };
            _transport = SendHttpAsync;
        }
    }

    private async Task<byte[]> SendHttpAsync(ReadOnlyMemory<byte> request, CancellationToken token)
    {
        string? credential = Options.KeyVariable == null ? "local" : Environment.GetEnvironmentVariable(Options.KeyVariable);
        if (string.IsNullOrWhiteSpace(credential) || credential.Length > 4096 ||
            credential.Any(c => c is <= ' ' or > '~'))
            throw new InvalidOperationException();
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        message.Content = new ReadOnlyMemoryContent(request);
        message.Content.Headers.ContentType = new("application/json");
        using var response = await _http!.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException();
        var headers = response.Content.Headers;
        if (headers.ContentLength is > SystemOne.MaximumResponse || headers.ContentEncoding.Count != 0 ||
            !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[SystemOne.MaximumResponse + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0)
                return buffer[..length];
            length += read;
        }
        throw new InvalidDataException();
    }

    private async Task<Response> SendAsync(byte[] payload, IReadOnlyDictionary<string, Question> questions,
        CancellationToken token)
    {
        if (payload.Length > 128 * 1024)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        byte[] data = await _transport!(payload, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return SystemOne.Parse(data, Options.Model, questions);
    }

    private async Task<T> RunAsync<T>(double seconds, Func<CancellationToken, Task<T>> operation,
        Func<DecisionStatus, T> fallback, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_transport == null || _lifetime.IsCancellationRequested)
            return fallback(DecisionStatus.Unavailable);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = deadline.Token;
        try
        {
            await _slot.WaitAsync(token).ConfigureAwait(false);
            // Keep the single local slot occupied until even a non-cooperative callback has actually stopped.
            async Task<T> Invoke()
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    return await operation(token).ConfigureAwait(false);
                }
                catch (InvalidDataException) { return fallback(DecisionStatus.InvalidResponse); }
                catch (TimeoutException) { return fallback(DecisionStatus.TimedOut); }
                catch (OperationCanceledException) { return fallback(DecisionStatus.TimedOut); }
                catch (Exception) { return fallback(DecisionStatus.Unavailable); }
                finally { _slot.Release(); }
            }

            var result = await Task.Run(Invoke).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return fallback(_lifetime.IsCancellationRequested ? DecisionStatus.Unavailable : DecisionStatus.TimedOut);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _ = StopAsync();
        _http?.Dispose();
    }

    private int _disposed;

    private async Task StopAsync()
    {
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { }
        finally { _stop.Dispose(); }
    }
}
