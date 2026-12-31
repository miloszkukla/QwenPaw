using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Authorization;

internal static class OAuthJson
{
    internal static string? Text(this JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new OAuthException(OAuthFailure.Protocol);
    }

    internal static string Required(this JsonElement root, string name) =>
        root.Text(name) is { Length: > 0 } value ? value : throw new OAuthException(OAuthFailure.Protocol);

    internal static int Positive(this JsonElement root, string name, int fallback = 0)
    {
        if (!root.TryGetProperty(name, out var value))
            return fallback > 0 ? fallback : throw new OAuthException(OAuthFailure.Protocol);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed) && parsed > 0)
            return parsed;
        throw new OAuthException(OAuthFailure.Protocol);
    }

    internal static string[] Strings(this JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 256)
            throw new OAuthException(OAuthFailure.Protocol);
        return value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String
            ? v.GetString()! : throw new OAuthException(OAuthFailure.Protocol)).ToArray();
    }
}

internal readonly record struct OAuthReply(HttpStatusCode Status, JsonElement Data)
{
    internal bool Success => Status is HttpStatusCode.OK or HttpStatusCode.Created && Error == null;
    internal string? Error => Data.Text("error");
    public override string ToString() => $"OAuth HTTP {(int)Status}";
}

internal sealed class OAuthTransport(HttpClient http)
{
    internal static readonly OAuthTransport Shared = new(new HttpClient(NewHandler()) { Timeout = Timeout.InfiniteTimeSpan });
    private const int MaximumBytes = 256 * 1024;

    internal static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal Task<Uri?> ChallengeAsync(Uri resource, CancellationToken token) =>
        SendAsync(resource, null, static (response, _) =>
        {
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return Task.FromResult<Uri?>(null);
            Uri? found = null;
            foreach (var header in response.Headers.WwwAuthenticate)
            {
                if (!header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || header.Parameter == null)
                    continue;
                foreach (string part in Parameters(header.Parameter))
                {
                    if (!NameValueHeaderValue.TryParse(part, out var pair) ||
                        !pair.Name.Equals("resource_metadata", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (found != null || pair.Value == null)
                        throw new OAuthException(OAuthFailure.Discovery);
                    found = OAuthContext.Endpoint(pair.Value.Trim('"'));
                }
            }
            return Task.FromResult(found);
        }, token);

    private static IEnumerable<string> Parameters(string value)
    {
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && quoted)
                i++;
            else if (value[i] == '"')
                quoted = !quoted;
            else if (value[i] == ',' && !quoted)
            {
                yield return value[start..i].Trim();
                start = i + 1;
            }
        }
        if (quoted)
            throw new OAuthException(OAuthFailure.Discovery);
        yield return value[start..].Trim();
    }

    internal Task<JsonElement?> MetadataAsync(Uri url, CancellationToken token) =>
        SendAsync<JsonElement?>(url, null, static async (response, ct) =>
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return null;
            if (response.StatusCode != HttpStatusCode.OK)
                throw new OAuthException(OAuthFailure.Discovery);
            return await ReadAsync(response, ct).ConfigureAwait(false);
        }, token);

    internal Task<OAuthReply> PostAsync(Uri url, Dictionary<string, string> form, CancellationToken token) =>
        PostAsync(url, new FormUrlEncodedContent(form), token);

    internal Task<OAuthReply> PostJsonAsync(Uri url, object payload, CancellationToken token) =>
        PostAsync(url, new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), token);

    private Task<OAuthReply> PostAsync(Uri url, HttpContent content, CancellationToken token) =>
        SendAsync(url, content, static async (response, ct) =>
        {
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.BadRequest
                or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
                throw new OAuthException(OAuthFailure.Protocol);
            return new OAuthReply(response.StatusCode, await ReadAsync(response, ct).ConfigureAwait(false));
        }, token);

    private async Task<T> SendAsync<T>(Uri url, HttpContent? content,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken token)
    {
        using var request = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new OAuthException(OAuthFailure.UnsafeEndpoint);
            return await read(response, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new OAuthException(OAuthFailure.Transport);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new OAuthException(OAuthFailure.Transport);
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        var headers = response.Content.Headers;
        if (headers.ContentLength > MaximumBytes || headers.ContentEncoding.Count != 0)
            throw new OAuthException(OAuthFailure.Protocol);
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
                break;
            if (memory.Length + read > MaximumBytes)
                throw new OAuthException(OAuthFailure.Protocol);
            memory.Write(buffer, 0, read);
        }
        try
        {
            var json = JsonElement.Parse(memory.GetBuffer().AsSpan(0, (int)memory.Length),
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            return json.ValueKind == JsonValueKind.Object ? json : throw new OAuthException(OAuthFailure.Protocol);
        }
        catch (JsonException)
        {
            throw new OAuthException(OAuthFailure.Protocol);
        }
    }
}
