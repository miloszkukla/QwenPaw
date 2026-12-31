using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace QwenPaw.PowerContext;

internal sealed class PowerContextException(string message) : Exception(message);

internal sealed class PowerContextClient : IDisposable
{
    private const int ResponseLimit = 3 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly string _scope;
    private readonly TimeSpan _timeout;
    private readonly string? _token;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopping;
    private int _disposed;

    internal PowerContextClient(PowerContextOptions options, string scope, string? token, HttpMessageHandler? transport)
    {
        _scope = scope;
        _timeout = TimeSpan.FromSeconds(options.Timeout);
        _token = string.IsNullOrEmpty(token) ? null : token;
        _stopping = _shutdown.Token;
        _http = new(transport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal Task<IReadOnlyList<MemoryHit>> SearchAsync(string query, int limit, CancellationToken token)
    {
        CheckContent(query);
        return PostAsync("search", new { scope_id = _scope, query, limit }, root => MemoryHit.Parse(root, limit, _token), token);
    }

    internal Task RememberAsync(string kind, string text, CancellationToken token)
    {
        CheckContent(kind);
        CheckContent(text);
        return PostAsync("remember", new { scope_id = _scope, kind, text }, _ => true, token);
    }

    private void CheckContent(string value)
    {
        if (_token != null && value.Contains(_token, StringComparison.Ordinal))
            throw new PowerContextException("Cannot send the configured bearer token as memory content.");
    }

    private async Task<T> PostAsync<T>(string operation, object body, Func<JsonElement, T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _stopping.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        stop.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/memory/" + operation)
            {
                Content = JsonContent.Create(body)
            };
            if (_token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new PowerContextException($"PowerContext {operation} failed with HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > ResponseLimit)
                throw new PowerContextException("PowerContext response exceeds the size limit.");
            await response.Content.LoadIntoBufferAsync(ResponseLimit, stop.Token).ConfigureAwait(false);
            var buffer = await response.Content.ReadAsByteArrayAsync(stop.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(buffer, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var value = read(json.RootElement);
            stop.Token.ThrowIfCancellationRequested();
            return value;
        }
        catch (Exception) when (token.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw new OperationCanceledException(token.IsCancellationRequested ? token : _stopping);
        }
        catch (PowerContextException) { throw; }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            throw new PowerContextException($"PowerContext {operation} timed out.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new PowerContextException($"PowerContext {operation} returned an invalid response.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // HTTP errors, handler messages and server responses may contain credentials.
            throw new PowerContextException($"PowerContext {operation} failed.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _http.Dispose();
        _shutdown.Dispose();
    }
}
