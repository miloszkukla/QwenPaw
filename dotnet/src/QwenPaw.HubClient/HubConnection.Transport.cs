using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace QwenPaw.HubClient;

internal sealed partial class HubConnection
{
    private const int ControlBytes = 16 * 1024;
    private const int RequestBytes = 1024 * 1024;
    private const int ResponseBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        MaxDepth = 64
    };

    private static Uri Origin(string endpoint)
    {
        const string prefix = "http://127.0.0.1:";
        // Compare the original authority before Uri normalizes alternate IPv4 spellings.
        if (endpoint != null && endpoint.StartsWith(prefix, StringComparison.Ordinal))
        {
            var port = endpoint.AsSpan(prefix.Length);
            if (port.EndsWith('/')) port = port[..^1];
            if (port.Length is >= 1 and <= 5 && port[0] != '0' &&
                port.IndexOfAnyExceptInRange('0', '9') < 0 &&
                ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                return new Uri(endpoint, UriKind.Absolute);
        }
        throw new HubClientException("Enter a local Hub address such as http://127.0.0.1:8000.");
    }

    private Uri Target(string path, bool auth)
    {
        static HubClientException Invalid() => new("Invalid Hub request path.");
        if (string.IsNullOrEmpty(path) || path.Length > 8192 || !path.StartsWith("/api/", StringComparison.Ordinal))
            throw Invalid();
        int query = path.IndexOf('?');
        var route = query == -1 ? path : path[..query];
        for (int i = 5; i < path.Length; i++)
        {
            char c = path[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~' or '.' or ':' or '/')
                continue;
            if (query >= 0 && i >= query && c is '?' or '&' or '=' or '+' or ',')
                continue;
            if (c != '%' || i + 2 >= path.Length ||
                !byte.TryParse(path.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b) ||
                b < 32 || b == 127 || i < route.Length && b is 0x2F or 0x5C or 0x2E or 0x25 or 0x3F or 0x23)
                throw Invalid();
            i += 2;
        }
        if (route[5..].Split('/').Any(s => s is "" or "." or ".."))
            throw Invalid();
        var decoded = Uri.UnescapeDataString(route);
        if (!auth && decoded.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) && decoded != "/api/auth/verify")
            throw Invalid();
        if (!Uri.TryCreate(_origin, path, out var target) || target.Scheme != _origin.Scheme ||
            target.Authority != _origin.Authority || !target.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            throw Invalid();
        return target;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, Session? session,
        CancellationToken ct, Func<HttpResponseMessage, CancellationToken, Task<T>> receive,
        bool stream = false, bool logout = false)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, logout ? default : _lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(stream ? 100 : 30));
        var token = timeout.Token;
        HttpResponseMessage? response = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, Target(path, session == null || logout));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
            if (body != null)
            {
                bool control = path.StartsWith("/api/auth/", StringComparison.Ordinal) ||
                    path.StartsWith("/api/hub/", StringComparison.Ordinal);
                request.Content = JsonContent.Create(body, body.GetType(), options: Json);
                try { await request.Content.LoadIntoBufferAsync(control ? ControlBytes : RequestBytes, token).ConfigureAwait(false); }
                catch (HttpRequestException) { throw new HubClientException("The Hub request is too large."); }
            }
            if (session != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Bearer);
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            // Do not hand a request carrying a bearer or request body back to a stream observer.
            response.RequestMessage = null;
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && session != null && !logout)
                    End(session);
                throw Failure(response.StatusCode, session == null);
            }
            token.ThrowIfCancellationRequested();
            T result = await receive(response, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (stream) response = null;
            return result;
        }
        catch (HubClientException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !logout)
        {
            throw SignedOut();
        }
        catch (OperationCanceledException)
        {
            throw new HubClientException("The Hub request timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ObjectDisposedException)
        {
            throw new HubClientException("Could not reach the local Hub.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or
            ArgumentException or NotSupportedException or OverflowException)
        {
            throw InvalidReply();
        }
        finally { response?.Dispose(); }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!HasType(response, "application/json"))
            throw InvalidReply();
        var limit = typeof(T) == typeof(Grant) || typeof(T) == typeof(User) ? ControlBytes : ResponseBytes;
        if (response.Content.Headers.ContentLength > limit)
            throw InvalidReply();
        try { await response.Content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false); }
        catch (HttpRequestException) { throw InvalidReply(); }
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > limit) throw InvalidReply();
        var payload = JsonElement.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        return typeof(T) == typeof(JsonElement) ? (T)(object)payload : payload.Deserialize<T>(Json) ?? throw InvalidReply();
    }

    private static Task<bool> NoContentAsync(HttpResponseMessage response, CancellationToken ct) =>
        response.StatusCode == HttpStatusCode.NoContent ? Task.FromResult(true) : throw InvalidReply();

    private static Task<HttpResponseMessage> StreamHeadersAsync(HttpResponseMessage response, CancellationToken ct) =>
        response.StatusCode == HttpStatusCode.OK && HasType(response, "text/event-stream")
            ? Task.FromResult(response) : throw InvalidReply();

    private static bool HasType(HttpResponseMessage response, string expected) =>
        response.Content.Headers.ContentType is { } type &&
        string.Equals(type.MediaType, expected, StringComparison.OrdinalIgnoreCase) &&
        (type.CharSet == null || type.CharSet.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)) &&
        response.Content.Headers.ContentEncoding.Count == 0;

    private static HubClientException InvalidReply() => new("The Hub returned an invalid response.");
    private static HubClientException SignedOut() => new("Sign in to the Hub again.");

    private static HubClientException Failure(HttpStatusCode status, bool credentials) => status switch
    {
        HttpStatusCode.Unauthorized when credentials => new("Check your Hub username and password."),
        HttpStatusCode.Unauthorized => SignedOut(),
        HttpStatusCode.Forbidden => new("This account cannot perform that action."),
        HttpStatusCode.TooManyRequests when credentials => new("Too many sign-in attempts. Try again later."),
        HttpStatusCode.TooManyRequests => new("Hub limit reached. Check your token budget or try again later."),
        HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Gone when credentials =>
            new("Check your invitation and choose an available username."),
        HttpStatusCode.RequestEntityTooLarge => new("The Hub request is too large."),
        HttpStatusCode.BadRequest => new("Check your input and try again."),
        HttpStatusCode.NotFound => new("The requested Hub item is unavailable."),
        HttpStatusCode.Conflict => new("The Hub state changed. Refresh and try again."),
        HttpStatusCode.PaymentRequired => new("This request exceeds the available token budget."),
        HttpStatusCode.ServiceUnavailable => new("The Hub is unavailable. Try again later."),
        _ => new("The Hub could not complete this request.")
    };
}
