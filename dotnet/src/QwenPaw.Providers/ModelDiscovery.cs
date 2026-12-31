using System.Net;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

internal static class ModelDiscovery
{
    internal static async Task<IReadOnlyList<string>> FetchAsync(HttpClient client, Endpoint endpoint,
        CancellationToken token)
    {
        try
        {
            var uri = new Uri(endpoint.BaseUrl);
            if (endpoint.Protocol == ProviderKind.OpenAI
                && uri.Host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath == "/compatible-mode/v1")
            {
                var native = endpoint with { BaseUrl = new Uri(uri, "/api/v1").AbsoluteUri };
                try
                {
                    return await ReadPagesAsync(client, native, true, token).ConfigureAwait(false);
                }
                catch (ProviderException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    // Older DashScope gateways only expose the compatible model list.
                }
            }
            return await ReadPagesAsync(client, endpoint, false, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ProviderException.IsTransportOrProtocolError(ex))
        {
            token.ThrowIfCancellationRequested();
            throw ProviderException.Sanitize(ex);
        }
    }

    private static async Task<IReadOnlyList<string>> ReadPagesAsync(HttpClient client, Endpoint endpoint,
        bool nativeDirectory, CancellationToken token)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var kind = endpoint.Protocol;
        for (int page = 1; page <= 100; page++)
        {
            if (nativeDirectory)
                cursor = $"?page_no={page}&page_size=100";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await endpoint.SendAsync(client, null, timeout.Token, cursor).ConfigureAwait(false);
            var root = await WireJson.ReadAsync(response.Content, timeout.Token).ConfigureAwait(false);
            var rows = nativeDirectory ? root.Field("output").Field("models")
                : root.Field(kind is ProviderKind.Gemini or ProviderKind.Ollama ? "models" : "data");
            if (rows.ValueKind != JsonValueKind.Array || root.Field("success").ValueKind == JsonValueKind.False)
                throw new ProviderException("The provider returned an invalid model list.");

            var previous = seen.Count;
            string? last = null;
            foreach (var row in rows.EnumerateArray())
            {
                var id = (nativeDirectory ? row.Text("model") : kind switch
                {
                    ProviderKind.Gemini => row.Text("name"),
                    ProviderKind.Ollama => row.Text("name") ?? row.Text("model"),
                    _ => row.Text("id")
                })?.Trim();
                if (string.IsNullOrEmpty(id))
                    continue;

                last = id;
                seen.Add(id);
                if (nativeDirectory && row.Field("capabilities").ValueKind == JsonValueKind.Array
                    && !row.Items("capabilities").Any(c => c.ToString() is "TG" or "VU" or "Reasoning" or "Multimodal-Omni"))
                    continue;
                if (kind == ProviderKind.Gemini && row.Field("supportedGenerationMethods").ValueKind == JsonValueKind.Array
                    && !row.Items("supportedGenerationMethods").Any(m => m.ToString() == "generateContent"))
                    continue;
                ids.Add(kind == ProviderKind.Gemini ? Endpoint.ModelName(id) : id);
            }

            if (nativeDirectory)
            {
                if (root.Field("output").Number("total") is int total ? seen.Count >= total : rows.GetArrayLength() < 100)
                    return ids.ToArray();
                if (seen.Count == previous)
                    break;
                continue;
            }

            if (root.Text("nextPageToken") is { Length: > 0 } next)
                cursor = "?pageToken=" + Uri.EscapeDataString(next);
            else if (root.Field("has_more").ValueKind == JsonValueKind.True)
            {
                if ((root.Text("last_id") ?? last) is not { Length: > 0 } id)
                    break;
                cursor = (kind == ProviderKind.Anthropic ? "?after_id=" : "?after=") + Uri.EscapeDataString(id);
            }
            else
                return ids.ToArray();
            if (!cursors.Add(cursor))
                break;
        }
        throw new ProviderException("The model list was incomplete or the provider repeated a page.");
    }
}
