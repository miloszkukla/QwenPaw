# Web tools

`WebTools.Create()` returns an empty list. A host can opt into either tool independently. Supply these bindings to the interactive `PawRuntime` extension callback for the selected agent.

```csharp
using QwenPaw.Web;

var bindings = WebTools.Create(new WebOptions(
    SearchEnabled: true,
    FetchEnabled: true,
    Provider: SearchProvider.Tavily));
```

Both definitions have `RequiresApproval = true`. The runtime asks before executing each call. If you embed these callbacks outside the runtime, enforce equivalent consent before invoking `ToolBinding.Execute`. The model can supply only the search term or URL. Host settings choose the provider. Keep secrets out of search terms and URLs, which appear in the conversation.

## Search

`web_search` accepts a single `search_term` of up to 512 characters. It returns up to five numbered titles, public URLs and short excerpts. The provider key is read from the process environment for each invocation. An unset or blank variable selects anonymous access. Availability and rate limits depend on the provider.

| Provider | Optional variable | HTTPS endpoint |
| --- | --- | --- |
| AnySearch (default) | `ANYSEARCH_API_KEY` | `api.anysearch.com/v1/search` |
| Tavily | `TAVILY_API_KEY` | `api.tavily.com/search` |
| Firecrawl | `FIRECRAWL_API_KEY` | `api.firecrawl.dev/v2/search` |

An authenticated Tavily request can retry anonymously once on HTTP 401, 429 or 432. Firecrawl can do the same on HTTP 401. The retry uses the same service. Search never follows redirects. AnySearch quota errors are reported without adopting or storing new credentials from the response. HTTP error bodies and exception details stay out of tool results.

## Reading pages

`web_fetch` accepts a single `url` of up to 4096 characters. It performs a public HTTP or HTTPS GET on the scheme's default port. It can follow four redirects on the approved host and can upgrade HTTP to HTTPS. For a different host, submit the destination as a separate approved call. The HTTP client disables cookies, proxies, automatic redirects and propagated tracing headers, with normal certificate validation. DNS answers are checked together and the socket connects directly to a checked IP. A private or special-purpose answer blocks the connection.

HTML and XHTML are parsed locally with [AngleSharp](https://github.com/AngleSharp/AngleSharp). The reader keeps headings, code, lists, tables and resolved public links. It skips scripting, embedded media and hidden elements. There is no browser, script engine, resource loader or authenticated session. Plain text, Markdown, CSV, XML and JSON are returned as text. Binary media and PDFs are unsupported.

Calls have a 30-second budget and accept cancellation. Response bodies are limited to 2 MiB after decompression. Rendered pages are limited to 24,000 UTF-16 code units, with an explicit truncation marker. Results from the open web remain untrusted input. Review subsequent tool approvals independently.

The address exclusions draw on the [IANA IPv4 registry](https://www.iana.org/assignments/iana-ipv4-special-registry/) and [IANA IPv6 registry](https://www.iana.org/assignments/iana-ipv6-special-registry/). See also [OWASP's guidance for web requests](https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html). If your environment routes public IP ranges to internal services, apply network-level egress rules as well.

## Tests

From the `dotnet` directory, run `dotnet test tests/QwenPaw.Web.Tests -c Release`. Tests use simulated HTTP responses and DNS answers. No search account or live network is required.
