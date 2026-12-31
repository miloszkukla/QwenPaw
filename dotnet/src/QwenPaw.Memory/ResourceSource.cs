using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Web;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

/// <summary>One run, one approved provider set and a single aggregate download budget.</summary>
internal sealed class ResourceSource(AutoResourceKind kind, bool mirror, Func<HttpMessageHandler>? handlerFactory)
    : IDisposable
{
    internal const string Hub = "https://huggingface.co";
    internal const string Mirror = "https://hf-mirror.com";
    internal const string Arxiv = "https://arxiv.org";
    internal const string Cls = "https://www.cls.cn";
    internal const int MaxPdfBytes = 16 * 1024 * 1024;

    private HttpClient? client;
    private int remainingBytes = 64 * 1024 * 1024;
    private int remainingRequests = 64;
    internal string Catalog { get; } = mirror ? Mirror : Hub;
    public void Dispose() => client?.Dispose();

    internal async Task<JsonDocument> JsonAsync(string url, CancellationToken token)
    {
        byte[] bytes = await DownloadAsync(url, "application/json", 2 * 1024 * 1024, token).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("A resource feed contained invalid JSON.", ex);
        }
    }

    internal async Task<string?> RankingAsync(string url, CancellationToken token)
    {
        byte[] bytes = await DownloadAsync(url, "text/html", 4 * 1024 * 1024, token, optional: true).ConfigureAwait(false);
        return bytes.Length == 0 ? null : new UTF8Encoding(false, true).GetString(bytes);
    }

    internal Task<byte[]> PdfAsync(string id, CancellationToken token)
    {
        if (!ResourceText.PaperId.IsMatch(id))
            throw new InvalidDataException("Invalid paper ID.");
        return DownloadAsync($"{Arxiv}/pdf/{id}", "application/pdf", MaxPdfBytes, token);
    }

    internal async Task<byte[]> DownloadAsync(string url, string mime, int limit, CancellationToken token,
        bool optional = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "https" ||
            address.UserInfo.Length != 0 || !address.IsDefaultPort || address.Fragment.Length != 0)
            throw new UnauthorizedAccessException("This Auto Resource source is unavailable.");
        string origin = address.GetLeftPart(UriPartial.Authority);
        if (kind == AutoResourceKind.AutoFin ? origin != Cls : origin != Catalog && origin != Arxiv)
            throw new UnauthorizedAccessException("This Auto Resource source is unavailable.");
        if (--remainingRequests < 0 || remainingBytes <= 0)
            throw new InvalidDataException("Auto Resource exceeded the per-run download budget.");

        if (client == null)
        {
            var handler = handlerFactory?.Invoke() ?? WebTools.CreatePublicHandler();
            if (handler is SocketsHttpHandler sockets)
                sockets.AutomaticDecompression = DecompressionMethods.None;
            client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
        else if (kind == AutoResourceKind.AutoFin && handlerFactory == null)
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd("QwenPaw/1.0");
        request.Headers.Accept.ParseAdd(mime);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (kind == AutoResourceKind.AutoFin)
            request.Headers.Referrer = new Uri(Cls + "/telegraph");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri != address || (int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("Auto Resource refuses redirects.");
        if (optional && response.StatusCode == HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        var headers = response.Content.Headers;
        int available = Math.Min(remainingBytes, limit);
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentEncoding.Count != 0 ||
            !string.Equals(headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase) ||
            headers.ContentLength > available)
            throw new InvalidDataException("A resource had an unexpected type, encoding or size.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > available)
                throw new InvalidDataException("A resource exceeded the download budget.");
            remainingBytes -= read;
            output.Write(chunk, 0, read);
        }
        timeout.Token.ThrowIfCancellationRequested();
        if (output.Length == 0 || headers.ContentLength is long length && output.Length != length)
            throw new InvalidDataException("The resource transfer was empty or incomplete.");
        return output.ToArray();
    }
}

internal static class ResourceText
{
    internal static readonly Regex PaperId = new(@"\A[0-9]{4}\.[0-9]{4,5}\z", RegexOptions.NonBacktracking);
    internal static readonly Regex NewsId = new(@"\A[1-9][0-9]{0,18}\z", RegexOptions.NonBacktracking);
    private static readonly Regex Html = new(@"<[^>]*>", RegexOptions.NonBacktracking);
    private static readonly Regex Spaces = new(@"[\s\p{Cc}\p{Cf}]+", RegexOptions.NonBacktracking);
    private static readonly Regex Active = new(@"[\[\]{}<>\\#*_~|@&\x60]", RegexOptions.NonBacktracking);

    // Data in generated notes is always quoted. Disable active Markdown, marker comments,
    // message links, hashtags and bidi controls inside the quotes and note titles.
    internal static string Clean(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.Length > 256 * 1024 || WorkspaceService.ContainsCredentials(value))
            throw new InvalidDataException("Resource text is too large or contains credentials.");
        string text = WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormKC);
        text = Spaces.Replace(Html.Replace(text, " "), " ").Trim();
        if (WorkspaceService.ContainsCredentials(text))
            throw new InvalidDataException("Resource text contains credentials.");
        text = Active.Replace(text, m => ((char)(m.Value[0] + 0xfee0)).ToString())
            .Replace("://", "：//").Replace("www.", "www．", StringComparison.OrdinalIgnoreCase);
        return Clip(text, limit);
    }

    internal static bool SafeTitle(string value) =>
        value.Length is > 0 and <= 180 && !Active.IsMatch(value) &&
        !Regex.IsMatch(value, @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]", RegexOptions.NonBacktracking) &&
        !value.Contains("://", StringComparison.Ordinal) &&
        !value.Contains("www.", StringComparison.OrdinalIgnoreCase) && !WorkspaceService.ContainsCredentials(value);

    // Check both the label and the canonical target. A URL copied into a quote is not a citation.
    internal static string? Citation(string line)
    {
        bool paper = line.StartsWith("- [arXiv ", StringComparison.Ordinal);
        if (!paper && !line.StartsWith("- [CLS ", StringComparison.Ordinal)) return null;
        int offset = paper ? 9 : 7;
        int end = line.IndexOf("](", StringComparison.Ordinal);
        if (end <= offset || end > offset + 19) return null;
        string id = line[offset..end];
        if (!(paper ? PaperId : NewsId).IsMatch(id)) return null;
        string url = paper ? $"{ResourceSource.Arxiv}/abs/{id}" : $"{ResourceSource.Cls}/detail/{id}";
        return line[end..] == $"]({url})" ? url : null;
    }

    internal static string Plain(JsonElement obj, string name, int limit) =>
        obj.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? Clean(element.GetString(), limit) : "";

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
