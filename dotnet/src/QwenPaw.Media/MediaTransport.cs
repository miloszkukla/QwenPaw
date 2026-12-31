using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Media;

internal sealed class MediaTransport(HttpClient http, Func<string, string?> environment)
{
    internal static readonly MediaTransport Shared = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        MaxConnectionsPerServer = 4,
        MaxResponseHeadersLength = 64,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = Timeout.InfiniteTimeSpan }, Environment.GetEnvironmentVariable);

    internal static string Base(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 ||
            uri.Scheme == "http" && !uri.IsLoopback || baseUrl.Length > 4096 || baseUrl.Any(char.IsControl))
            throw new ArgumentException("Choose an HTTPS base URL or a loopback HTTP address without credentials or query parameters.");
        return uri.AbsoluteUri.TrimEnd('/');
    }

    internal static string OpenAI(string baseUrl, string route)
    {
        var root = Base(baseUrl);
        if (root.EndsWith(route, StringComparison.Ordinal))
            return root;
        if (new Uri(root).AbsolutePath == "/")
            root += "/v1";
        return root + route;
    }

    internal static void Validate(string model, string? variable, int timeout)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 512 || model.Any(char.IsControl))
            throw new ArgumentException("Choose a model name.");
        if (!string.IsNullOrEmpty(variable) && (variable.Length > 256 ||
            variable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new ArgumentException("Use an environment variable name for credentials.");
        if (timeout is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Choose a timeout between 1 and 300 seconds.");
    }

    internal async Task<JsonElement> PostAsync(string url, HttpContent content, string? keyVariable,
        bool gemini, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.Add(new("application/json"));
        string? key = null;
        if (!string.IsNullOrEmpty(keyVariable))
        {
            key = environment(keyVariable)?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
                throw new MediaException("The selected API key variable is missing or invalid.");
            if (gemini)
                request.Headers.Add("x-goog-api-key", key);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new MediaException($"The configured service returned HTTP {(int)response.StatusCode}.");
        const int limit = 2 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit || response.Content.Headers.ContentEncoding.Count > 0)
            throw new MediaException("The service returned oversized or unsupported data.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = await ReadAsync(stream, limit, token).ConfigureAwait(false);
        var result = JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (result.ValueKind != JsonValueKind.Object || result.TryGetProperty("error", out var error) &&
            error.ValueKind != JsonValueKind.Null)
            throw new MediaException("The configured service returned an error.");
        if (key is { Length: > 0 } && result.TryGetProperty("text", out var text) &&
            text.ValueKind == JsonValueKind.String && text.GetString()!.Contains(key, StringComparison.Ordinal))
            throw new MediaException("The configured service returned sensitive data.");
        return result;
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > limit)
                throw new MediaException("The data exceeds the size limit.");
            output.Write(chunk, 0, read);
        }
    }

    internal static async Task<T> RunAsync<T>(int seconds, Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var result = await operation(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The configured service timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or
            InvalidOperationException or UnauthorizedAccessException or Win32Exception or FormatException or
            DecoderFallbackException)
        {
            token.ThrowIfCancellationRequested();
            throw new MediaException("The service could not process this request. Check the configuration and input.");
        }
    }
}
