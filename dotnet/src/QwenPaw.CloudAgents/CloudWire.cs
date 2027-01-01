using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QwenPaw.Web;

namespace QwenPaw.CloudAgents;

internal static class CloudWire
{
    internal const int DiscoveryBytes = 256 * 1024;
    internal const int ReplyBytes = 2 * 1024 * 1024;
    internal const int EventBytes = 64 * 1024;

    internal static HttpMessageHandler Handler()
    {
        var handler = PublicNetwork.CreateHandler();
        handler.AutomaticDecompression = DecompressionMethods.None;
        return handler;
    }

    internal static HttpRequestMessage Request(HttpMethod method, string url, bool a2a = true)
    {
        var request = new HttpRequestMessage(method, url);
        if (a2a)
            request.Headers.Add("A2A-Version", "1.0.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        HttpResponseMessage response;
        try
        {
            response = await pending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = pending.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }

        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentEncoding.Count != 0 ||
            response.RequestMessage?.RequestUri is { } actual && actual != request.RequestUri)
        {
            var code = (int)response.StatusCode;
            response.Dispose();
            throw new CloudAgentException($"Cloud agent request rejected (HTTP {code}). Check status before retrying.");
        }
        return response;
    }

    internal static async Task<JsonElement> GetAsync(HttpClient http, string url, CancellationToken token, bool a2a = true)
    {
        using var request = Request(HttpMethod.Get, url, a2a);
        using var response = await SendAsync(http, request, token).ConfigureAwait(false);
        return await ReadJsonAsync(response.Content, DiscoveryBytes, token).ConfigureAwait(false);
    }

    internal static async Task<JsonElement> ReadJsonAsync(HttpContent content, int maximum, CancellationToken token)
    {
        string? type = content.Headers.ContentType?.MediaType;
        if (type == null || !type.Equals("application/json", StringComparison.OrdinalIgnoreCase) &&
            !type.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            throw CloudAgentException.Invalid();
        if (content.Headers.ContentLength > maximum)
            throw CloudAgentException.Limit();
        using var input = await content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(chunk, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            if (read == 0)
                return Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            if (read + buffer.Length > maximum)
                throw CloudAgentException.Limit();
            buffer.Write(chunk, 0, read);
        }
    }

    internal static JsonElement Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        var result = JsonElement.Parse(bytes, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        return result.ValueKind == JsonValueKind.Object ? result : throw CloudAgentException.Invalid();
    }

    internal static JsonElement Field(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    internal static string Text(this JsonElement item, string name, int maximum = 1024)
    {
        var field = item.Field(name);
        if (field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return "";
        string text = field.ValueKind == JsonValueKind.String ? field.GetString()! : throw CloudAgentException.Invalid();
        if (text.Length > maximum)
            throw CloudAgentException.Limit();
        return text;
    }

    internal static IEnumerable<JsonElement> Items(this JsonElement item, string name, int maximum)
    {
        var array = item.Field(name);
        if (array.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            yield break;
        if (array.ValueKind != JsonValueKind.Array)
            throw CloudAgentException.Invalid();
        if (array.GetArrayLength() > maximum)
            throw CloudAgentException.Limit();
        foreach (var value in array.EnumerateArray())
            yield return value.ValueKind == JsonValueKind.Object ? value : throw CloudAgentException.Invalid();
    }

    internal static bool Flag(this JsonElement item, string name) =>
        item.Field(name).ValueKind == JsonValueKind.True;
}