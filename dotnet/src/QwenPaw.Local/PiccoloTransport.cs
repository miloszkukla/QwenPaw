using System.Net;
using System.Text.Json;

namespace QwenPaw.Local;

internal sealed class PiccoloTransport : IDisposable
{
    private const int RequestLimit = 128 * 1024;
    private const int ResponseLimit = 64 * 1024;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    private readonly HttpClient _client;

    internal PiccoloTransport(int port, string key)
    {
        _client = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxConnectionsPerServer = 1,
            MaxResponseHeadersLength = 16,
            AutomaticDecompression = DecompressionMethods.None
        })
        {
            BaseAddress = new($"http://127.0.0.1:{port}/v1/"),
            Timeout = TimeSpan.FromMinutes(10),
            MaxResponseContentBufferSize = ResponseLimit
        };
        _client.DefaultRequestHeaders.Authorization = new("Bearer", key);
    }

    internal async Task VerifyAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "models");
        byte[] response = await ExchangeAsync(request, token).ConfigureAwait(false);
        try
        {
            var models = JsonElement.Parse(response, Strict).GetProperty("data");
            if (models.GetArrayLength() == 1 && models[0].GetProperty("id").GetString() == PiccoloServer.Model)
            {
                var outputs = models[0].GetProperty("architecture").GetProperty("output_modalities");
                if (outputs.GetArrayLength() == 1 && outputs[0].GetString() == "decisions")
                    return;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new InvalidDataException("This server did not advertise the pinned Piccolo decision model.");
    }

    internal async Task<byte[]> SendAsync(ReadOnlyMemory<byte> request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Length is < 1 or > RequestLimit)
            throw new InvalidDataException("Invalid Piccolo request size.");
        var payload = request.ToArray();
        if (!IsDecision(payload))
            throw new InvalidDataException("Expected a SystemOne request for the pinned Piccolo model.");
        using var message = new HttpRequestMessage(HttpMethod.Post, "systemone")
        {
            Content = new ByteArrayContent(payload)
        };
        message.Content.Headers.ContentType = new("application/json");
        return await ExchangeAsync(message, token).ConfigureAwait(false);
    }

    private static bool IsDecision(byte[] payload)
    {
        try
        {
            var root = JsonElement.Parse(payload, Strict);
            if (root.GetProperty("model").GetString() != PiccoloServer.Model || root.EnumerateObject().Count() != 3 ||
                root.GetProperty("state").ValueKind is not (JsonValueKind.Object or JsonValueKind.String))
                return false;
            var questions = root.GetProperty("questions");
            return questions.EnumerateObject().Count() is > 0 and <= 64 &&
                questions.EnumerateObject().All(q => q.Name.Length is > 0 and <= 128 &&
                    q.Value.GetProperty("type").GetString() is "noul" or "choice" &&
                    !string.IsNullOrWhiteSpace(q.Value.GetProperty("instructions").GetString()));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<byte[]> ExchangeAsync(HttpRequestMessage message, CancellationToken token)
    {
        try
        {
            // ResponseContentRead caps chunked and fixed-length bodies and applies the timeout to the whole exchange.
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseContentRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"The local decision request failed (HTTP {(int)response.StatusCode}).");
            var headers = response.Content.Headers;
            if (headers.ContentEncoding.Count != 0 ||
                !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected an uncompressed Piccolo JSON response.");
            var content = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return content.Length is > 0 and <= ResponseLimit ? content :
                throw new InvalidDataException("Invalid Piccolo response size.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The local decision request was interrupted or timed out.");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException("The Piccolo response exceeded the local limit.");
        }
        catch (HttpRequestException)
        {
            throw new IOException("Could not reach the local decision service.");
        }
    }

    public void Dispose() => _client.Dispose();
}
