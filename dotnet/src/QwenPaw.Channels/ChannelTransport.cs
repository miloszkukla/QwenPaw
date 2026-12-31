using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Channels;

using System.Net.WebSockets;

internal sealed class ChannelTransport(HttpMessageHandler? handler) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // The bot authenticates after the upgrade. A redirect could change who receives the credential.
    private static readonly HttpMessageInvoker WebSocketHandshake = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    private readonly HttpClient _client = new(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { MaxResponseContentBufferSize = 8 * 1024 * 1024 };
    private int _running;

    public static string Credential(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidOperationException($"Missing or invalid credential in {variable}.");
        return value;
    }

    public async Task RunAsync(IChannelHandler receiver, CancellationToken cancellationToken,
        Func<IChannelHandler, CancellationToken, Task> receive)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("This channel is already receiving.");
        try
        {
            await receive(receiver, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    public async Task<JsonElement> PostAsync(string url, string? bearer, object? body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = body is null ? new FormUrlEncodedContent([]) : JsonContent.Create(body, options: JsonOptions);

        var result = await SendRequestAsync(request, cancellationToken);
        if (result.Field("ok").ValueKind != JsonValueKind.True)
            throw new HttpRequestException("Channel API rejected the request.");
        return result;
    }

    public static Uri ValidateBaseUri(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || string.IsNullOrEmpty(endpoint.Host) ||
            !(endpoint.Scheme == "https" || (endpoint.Scheme == "http" && endpoint.IsLoopback)))
            throw new ArgumentException("Expected an HTTPS or loopback HTTP server base URL.", nameof(endpoint));
        return endpoint.AbsolutePath.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + "/");
    }

    public async Task<JsonElement> RequestAsync(HttpMethod method, Uri url, string scheme, string credential,
        object? body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, credential);
        if (scheme == "Bot" && url.Host == "discord.com")
            request.Headers.UserAgent.ParseAdd("DiscordBot (https://github.com/agentscope-ai/QwenPaw, 1.0)");
        if (body != null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        return await SendRequestAsync(request, cancellationToken);
    }

    public async Task<JsonElement> SendJsonAsync(HttpMethod method, Uri url, object? body,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? headers = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, url);
        if (headers != null)
        {
            foreach (var (name, value) in headers)
            {
                if (value.Any(c => c < 32 || c > 126) || !request.Headers.TryAddWithoutValidation(name, value))
                    throw new InvalidOperationException("Invalid channel request header.");
            }
        }
        if (body != null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        return await SendRequestAsync(request, cancellationToken);
    }

    private async Task<JsonElement> SendRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Telegram credentials are in the URL. Never propagate the request URI or a raw error body.
        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new HttpRequestException("Channel transport failed. Delivery status is unknown.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Channel HTTP request failed.", null, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, cancellationToken);
        }
    }

    public static async Task<WebSocket> ConnectAsync(Uri url, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(url, WebSocketHandshake, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new WebSocketException("Channel WebSocket connection failed.");
        }
    }

    public static async Task<JsonElement?> ReadAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var data = new MemoryStream();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (part.MessageType == WebSocketMessageType.Close)
                return null;
            if (part.MessageType != WebSocketMessageType.Text || data.Length + part.Count > 1024 * 1024)
                throw new InvalidDataException("Invalid channel WebSocket frame.");
            data.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
                return JsonSerializer.Deserialize<JsonElement>(data.GetBuffer().AsSpan(0, (int)data.Length));
        }
    }

    public static Task SendAsync(WebSocket socket, object frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = JsonSerializer.SerializeToUtf8Bytes(frame);
        return socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, cancellationToken);
    }

    public static IEnumerable<string> Chunks(string text, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        int start = 0;
        while (text.Length - start > limit)
        {
            int end = start + limit;
            int boundary = text.LastIndexOf('\n', end - 1, limit / 2);
            if (boundary < 0)
                boundary = text.LastIndexOf(' ', end - 1, limit / 2);
            if (boundary >= 0)
                end = boundary + 1;
            else if (char.IsHighSurrogate(text[end - 1]))
                end--;
            yield return text[start..end];
            start = end;
        }
        yield return text[start..];
    }

    public void Dispose() => _client.Dispose();
}

internal static class JsonFields
{
    public static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property : default;

    public static string? Text(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    public static long? Number(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt64(out long id)
            ? id : null;
}
