using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Web;

namespace QwenPaw.Creative;

internal sealed class CreativeTransport(HttpClient api, HttpClient downloads, Func<string, string?> credential,
    Func<TimeSpan, CancellationToken, Task> delay)
{
    internal static readonly CreativeTransport Shared = new(CreateClient(), CreateClient(),
        Core.ConnectorEnvironment.Read, Task.Delay);
    private const int JsonLimit = 1024 * 1024;
    private const int Base64Limit = (CreativeAsset.ImageLimit + 2) / 3 * 4 + 65536;
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    private static HttpClient CreateClient()
    {
        var handler = PublicNetwork.CreateHandler();
        handler.AutomaticDecompression = DecompressionMethods.None;
        handler.MaxResponseHeadersLength = 32;
        return new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<T> RunAsync<T>(CreativeOptions options, Func<string, CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(options.Deadline));
        try
        {
            var key = credential(options.KeyVariable);
            if (string.IsNullOrEmpty(key) || key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
                throw new CreativeException("The selected provider credential is missing or invalid.");
            var result = await operation(key, lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The local wait timed out. An accepted provider job may still be running.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
            InvalidOperationException or JsonException or KeyNotFoundException or FormatException or OverflowException or
            System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new CreativeException("The generation exchange failed. Check the provider before resubmitting.");
        }
    }

    internal async Task<JsonElement> SubmitAsync(CreativeOptions options, string operation, object payload,
        string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        if (body.Length > 44 * 1024 * 1024)
            throw new CreativeException("The generation request exceeds the local upload limit.");
        using var submit = new HttpRequestMessage(HttpMethod.Post, options.Endpoint(operation))
        {
            Content = new ByteArrayContent(body)
        };
        submit.Content.Headers.ContentType = new("application/json");
        if (operation == CreativeOptions.Wan)
            submit.Headers.Add("X-DashScope-Async", "enable");
        bool gpt = options.Provider == CreativeProvider.GptImage2;
        var response = await ApiAsync(submit, key, gpt ? Base64Limit : JsonLimit, token).ConfigureAwait(false);
        if (gpt)
            return response;
        var output = response.GetProperty("output");
        if (!output.TryGetProperty("task_id", out var task))
        {
            if (operation != CreativeOptions.Wan && !output.TryGetProperty("task_status", out _))
                return output;
            throw new CreativeException("The provider returned no valid task identifier.");
        }

        string? id = task.GetString();
        if (string.IsNullOrEmpty(id) || id.Length > 128 ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new CreativeException("Invalid provider task identifier.");
        var poll = options.Endpoint("/tasks/" + id);
        // Never repeat a paid POST. Poll only the original API root, ignoring any server-provided status URL.
        for (int attempts = 0; ; attempts++)
        {
            token.ThrowIfCancellationRequested();
            string? status = output.TryGetProperty("task_status", out var value) ? value.GetString() : null;
            if (status == "SUCCEEDED")
                return output;
            if (status is not ("PENDING" or "RUNNING") && (attempts > 0 || status != null))
                throw new CreativeException("The provider job failed or returned an unknown status.");
            if (attempts >= options.Deadline / 5)
                throw new TimeoutException("The provider job exceeded the polling limit.");
            await delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            using var query = new HttpRequestMessage(HttpMethod.Get, poll);
            var result = await ApiAsync(query, key, JsonLimit, token).ConfigureAwait(false);
            output = result.GetProperty("output");
            if (output.GetProperty("task_id").GetString() != id)
                throw new CreativeException("The provider returned a different job.");
        }
    }

    private async Task<JsonElement> ApiAsync(HttpRequestMessage request, string key, int maximum, CancellationToken token)
    {
        request.Headers.Authorization = new("Bearer", key);
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Accepted))
            throw new CreativeException($"The generation provider returned HTTP {(int)response.StatusCode}.");
        string? type = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(type, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new CreativeException("Expected a JSON response from the generation provider.");
        var bytes = await ReadAsync(response.Content, maximum, token).ConfigureAwait(false);
        var root = JsonElement.Parse(bytes, Strict);
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
            root.TryGetProperty("code", out var code) && code.ValueKind != JsonValueKind.Null)
            throw new CreativeException("The provider rejected the generation request.");
        return root;
    }

    internal static Uri DownloadUrl(string? value, string key)
    {
        if (!CreativeUrls.TryPublic(value, out var url) || url.Scheme != "https" ||
            url.AbsoluteUri.Contains(key, StringComparison.Ordinal) ||
            Uri.UnescapeDataString(url.AbsoluteUri).Contains(key, StringComparison.Ordinal))
            throw new CreativeException("The provider returned an unsafe download address.");
        return url;
    }

    internal async Task<(byte[] Bytes, string? Type)> DownloadAsync(Uri url, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await downloads.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new CreativeException($"The media download returned HTTP {(int)response.StatusCode}.");
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var bytes = await ReadAsync(response.Content, maximum, token).ConfigureAwait(false);
        return (bytes, type);
    }

    internal static async Task<byte[]> ReadAsync(HttpContent content, int maximum, CancellationToken token)
    {
        long? expected = content.Headers.ContentLength;
        if (maximum < 1 || expected is <= 0 || expected > maximum || content.Headers.ContentEncoding.Count > 0)
            throw new CreativeException("Unexpected response length or encoding.");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var data = new MemoryStream((int)(expected ?? 0));
        var chunk = new byte[65536];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
                break;
            if (read > maximum - data.Length)
                throw new CreativeException("The media response exceeded the local limit.");
            data.Write(chunk, 0, read);
        }
        token.ThrowIfCancellationRequested();
        if (data.Length == 0 || expected != null && data.Length != expected)
            throw new CreativeException("The media response was empty or incomplete.");
        return data.ToArray();
    }
}
