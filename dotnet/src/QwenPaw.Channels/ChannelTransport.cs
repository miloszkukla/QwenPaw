using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Channels;

internal sealed class ChannelTransport(HttpMessageHandler? handler) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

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
            JsonElement result = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, cancellationToken);
            if (result.Field("ok").ValueKind != JsonValueKind.True)
                throw new HttpRequestException("Channel API rejected the request.");
            return result;
        }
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
