using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace QwenPaw.RemoteMemory;

internal sealed class RemoteError(string message, bool transient = false) : Exception(message)
{
    internal bool Transient { get; } = transient;
}

internal sealed class MemoryHttp : IDisposable
{
    private const int BodyLimit = 1024 * 1024;
    private readonly RemoteMemoryOptions _options;
    private readonly HttpClient _client;
    private readonly string _key;

    internal MemoryHttp(RemoteMemoryOptions options, string key, HttpMessageHandler? transport)
    {
        _key = key;
        _options = options;
        _client = new(transport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = options.Endpoint,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal void CheckText(string value)
    {
        if (value.Contains(_key, StringComparison.Ordinal))
            throw new RemoteError("Remote memory content contains the configured credential.");
    }

    internal string? ReadText(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidResponse();
        string text = value.GetString()!;
        CheckText(text);
        if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw InvalidResponse();
        return text.Trim();
    }

    internal RemoteError InvalidResponse() => new($"{_options.Label} returned an invalid response.");

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken token,
        bool ignoreBody = false, bool allowConflict = false)
    {
        token.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(_options.Timeout));
        bool adbpg = _options.Backend == RemoteMemoryBackend.Adbpg;
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (adbpg) request.Headers.Authorization = new AuthenticationHeaderValue("Token", _key);
            else request.Headers.Add("X-API-Key", _key);
            if (body != null)
            {
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token)
                .ConfigureAwait(false);
            if (allowConflict && response.StatusCode == HttpStatusCode.Conflict) return default;
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                throw new RemoteError($"{_options.Label} returned HTTP {status}.", status is 408 or 425 or 429 or >= 500);
            }
            if (ignoreBody) return default;
            if (response.Content.Headers.ContentLength > BodyLimit) throw InvalidResponse();
            await response.Content.LoadIntoBufferAsync(BodyLimit, stop.Token).ConfigureAwait(false);
            var buffer = await response.Content.ReadAsByteArrayAsync(stop.Token).ConfigureAwait(false);
            var root = JsonElement.Parse(buffer, new() { AllowDuplicateProperties = false, MaxDepth = 16 });
            stop.Token.ThrowIfCancellationRequested();
            return adbpg || method == HttpMethod.Get ? root : Unwrap(root);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (RemoteError) { throw; }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            throw new RemoteError($"{_options.Label} request timed out.", true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw InvalidResponse();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // HTTP and handler exceptions can carry URLs, response content and credentials.
            throw new RemoteError($"{_options.Label} request failed.", ex is HttpRequestException or IOException);
        }
    }

    private JsonElement Unwrap(JsonElement root)
    {
        string? status = ReadText(root, "status");
        if (status == "error")
        {
            var code = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                ? ReadText(error, "code") : null;
            throw new RemoteError("OpenViking returned an API error.",
                code is not ("UNAUTHENTICATED" or "PERMISSION_DENIED" or "INVALID_ARGUMENT"));
        }
        if (status != "ok" || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw InvalidResponse();
        return result;
    }

    public void Dispose() => _client.Dispose();
}
