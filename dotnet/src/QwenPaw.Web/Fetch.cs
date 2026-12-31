using System.Text;

namespace QwenPaw.Web;

internal static class Fetch
{
    internal static async Task<string> ReadAsync(HttpClient client, string url, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !PublicNetwork.IsPublic(target))
            throw new WebFailure("Provide a public HTTP or HTTPS page without credentials or a custom port.");
        var visited = new HashSet<Uri>();
        while (true)
        {
            if (visited.Count > 4 || !visited.Add(target))
                throw new WebFailure("The page redirected too many times.");

            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.UserAgent.ParseAdd("QwenPaw/1.0");
            request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml, text/plain, text/markdown, application/xml");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(target, location, out var next) ||
                    !PublicNetwork.IsPublic(next) ||
                    !next.IdnHost.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                    target.Scheme == "https" && next.Scheme != "https")
                    throw new WebFailure("The redirect left the approved host or requested an unsafe destination.");
                target = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw WebFailure.Status((int)response.StatusCode);
            var type = response.Content.Headers.ContentType;
            var mime = type?.MediaType?.ToLowerInvariant();
            if (mime is not ("text/html" or "application/xhtml+xml" or "text/plain" or "text/markdown" or
                "text/xml" or "application/xml" or "text/csv" or "application/json"))
                throw new WebFailure("The page must declare a supported text content type.");

            var bytes = await PublicNetwork.ReadAsync(response.Content, token).ConfigureAwait(false);
            var encoding = string.IsNullOrWhiteSpace(type?.CharSet) ? Encoding.UTF8
                : Encoding.GetEncoding(type.CharSet.Trim('"', '\''));
            var text = encoding.GetString(bytes).TrimStart('\uFEFF');
            if (text.Contains('\0'))
                throw new WebFailure("Binary content cannot be read as a web page.");
            var content = mime is "text/html" or "application/xhtml+xml"
                ? await Readable.MarkdownAsync(text, target, token).ConfigureAwait(false)
                : Readable.Bound(text.Trim());
            if (string.IsNullOrWhiteSpace(content))
                return "No content extracted from the page.";
            return $"Untrusted web content from {target.IdnHost}\n\n{content}";
        }
    }
}
