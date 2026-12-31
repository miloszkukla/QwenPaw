using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

internal sealed record Endpoint(ProviderProfile Profile, ProviderKind Protocol, string BaseUrl)
{
    internal static ProviderKind ProtocolFor(ProviderProfile profile) =>
        profile.Kind == ProviderKind.Ollama && Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri)
            && uri.AbsoluteUri.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal)
            ? ProviderKind.OpenAI : profile.Kind;

    internal static Endpoint For(ProviderProfile profile)
    {
        if (profile.Kind == ProviderKind.Codex)
            throw new ProviderException("Use the Codex harness for this provider. HTTP fallback cannot start Codex.");
        if (!Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new ProviderException("Use an HTTP(S) provider base URL without credentials, query or fragment.");

        var root = uri.AbsoluteUri.TrimEnd('/');
        var protocol = ProtocolFor(profile);
        switch (protocol)
        {
            case ProviderKind.Anthropic when !root.EndsWith("/v1", StringComparison.Ordinal):
                root += "/v1";
                break;
            case ProviderKind.Gemini when !root.EndsWith("/v1beta", StringComparison.Ordinal)
                                          && !root.EndsWith("/v1", StringComparison.Ordinal):
                root += "/v1beta";
                break;
            case ProviderKind.Ollama when !root.EndsWith("/api", StringComparison.Ordinal):
                root += "/api";
                break;
        }
        return new(profile, protocol, root);
    }

    private bool ManagedLocal => Profile.KeyVariable?.StartsWith(LoopbackCredential.Prefix, StringComparison.Ordinal) == true;

    // llama-server may evaluate the entire conversation on the CPU before sending headers.
    internal TimeSpan HeaderTimeout => TimeSpan.FromMinutes(ManagedLocal ? 5 : 2);

    private string ChatPath => Protocol switch
    {
        ProviderKind.OpenAI => "/chat/completions",
        ProviderKind.Responses => "/responses",
        ProviderKind.Anthropic => "/messages",
        ProviderKind.Gemini => $"/models/{Uri.EscapeDataString(ModelName(Profile.Model))}:streamGenerateContent?alt=sse",
        ProviderKind.Ollama => "/chat",
        _ => throw new ProviderException("Unsupported model provider.")
    };

    internal static string ModelName(string name) =>
        name.StartsWith("models/", StringComparison.Ordinal) ? name[7..] : name;

    internal async Task<HttpResponseMessage> SendAsync(HttpClient client, string? body,
        CancellationToken cancellationToken, string? page = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var defaults = client.DefaultRequestHeaders;
        if (defaults.Authorization != null || defaults.ProxyAuthorization != null || defaults.Contains("x-api-key")
            || defaults.Contains("x-goog-api-key") || defaults.Contains("Cookie"))
            throw new ProviderException("Provider credentials must be scoped to each request.");
        var path = body is not null ? ChatPath : Protocol == ProviderKind.Ollama ? "/tags" : "/models";
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, BaseUrl + path + page);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.Accept.Add(new(Protocol == ProviderKind.Ollama ? "application/x-ndjson" : "text/event-stream"));
        }
        request.Headers.Accept.Add(new("application/json"));
        if (Protocol == ProviderKind.Anthropic)
            request.Headers.Add("anthropic-version", "2023-06-01");

        if (ManagedLocal)
            client = LoopbackCredential.Resolve(this);
        else if (!string.IsNullOrEmpty(Profile.KeyVariable))
        {
            var name = Profile.KeyVariable;
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new ProviderException("Enter an environment variable name for the API key.");
            var key = Environment.GetEnvironmentVariable(name)?.Trim();
            if (string.IsNullOrWhiteSpace(key))
                throw new ProviderException("The configured API key environment variable is empty or missing.");
            if (key.Any(c => c is < '!' or > '~'))
                throw new ProviderException("The configured API key contains unsupported characters.");
            if (Protocol == ProviderKind.Anthropic)
                request.Headers.Add("x-api-key", key);
            else if (Protocol == ProviderKind.Gemini)
                request.Headers.Add("x-goog-api-key", key);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            if ((int)response.StatusCode is 400 or 413 or 422 or 429)
            {
                // Classify bounded errors without persisting or displaying provider-supplied text.
                try
                {
                    await response.Content.LoadIntoBufferAsync(65536, cancellationToken).ConfigureAwait(false);
                    var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (ProviderException.Classify(detail, response.StatusCode) is { } classified)
                        throw classified;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
                {
                    // Oversized, unreadable, or non-text error. Retain the HTTP status.
                }
            }
            throw ProviderException.FromStatus(response.StatusCode, response.Headers.RetryAfter);
        }
    }
}

/// <summary>Safe to display and persist. Raw provider payloads, transport details and credentials stay private.</summary>
public sealed class ProviderException : Exception
{
    internal bool IsContextOverflow { get; private init; }
    internal bool Retryable { get; }
    internal bool CanFallback { get; }
    private readonly TimeSpan? _retryAfter;
    public HttpStatusCode? StatusCode { get; }

    internal ProviderException(string message, bool transient = false, bool fallback = false,
        HttpStatusCode? status = null, TimeSpan? retryAfter = null) : base(message)
    {
        Retryable = transient;
        CanFallback = transient || fallback;
        StatusCode = status;
        _retryAfter = retryAfter;
    }

    internal TimeSpan Delay(int attempt)
    {
        var delay = _retryAfter ?? TimeSpan.FromMilliseconds((250 << attempt) + Random.Shared.Next(100));
        return TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 0, 10_000));
    }

    internal static ProviderException? Classify(string value, HttpStatusCode? status = null)
    {
        var detail = value.ToLowerInvariant();
        if (detail.Contains("context_length") || detail.Contains("context length")
            || detail.Contains("context_window_exceeded") || detail.Contains("exceeds the context")
            || detail.Contains("maximum context") || detail.Contains("too many input tokens")
            || detail.Contains("too many tokens") || detail.Contains("prompt is too long")
            || detail.Contains("input token count") && detail.Contains("exceeds"))
            return new("The request exceeds the model's context window.", status: status) { IsContextOverflow = true };
        if (detail.Contains("insufficient_quota") || detail.Contains("quota_exceeded"))
            return new("The provider reports insufficient quota.", fallback: true, status: status);
        if (detail.Contains("model_not_found") || detail.Contains("model not found"))
            return new("Model not found. Check the configured model name.", fallback: true, status: status);
        return null;
    }

    internal static ProviderException FromStatus(HttpStatusCode status, RetryConditionHeaderValue? retry = null)
    {
        var code = (int)status;
        var message = code switch
        {
            400 or 422 => "The provider rejected the request. Check model, tools and context length.",
            401 or 403 => "Authentication failed. Check the API key and model access.",
            402 => "The provider reports insufficient quota.",
            404 => "Model or endpoint not found. Check the model name and base URL.",
            408 or 504 => "The provider request timed out.",
            413 => "The request exceeds the provider's size limit.",
            429 => "The provider rate limit was reached.",
            >= 500 => "The provider is temporarily unavailable.",
            _ => "The provider rejected the request."
        };
        return new($"HTTP {code}. {message}", code is 408 or 429 or 500 or 502 or 503 or 504 or 529,
            code is 402 or 404, status, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
    }

    internal static bool IsTransportOrProtocolError(Exception ex) =>
        ex is ProviderException or HttpRequestException or IOException or OperationCanceledException
            or JsonException or InvalidDataException or FormatException or TimeoutException;

    internal static ProviderException Sanitize(Exception ex) => ex switch
    {
        ProviderException safe => safe,
        OperationCanceledException or TimeoutException => new("The provider request timed out.", true),
        HttpRequestException { StatusCode: { } status } => FromStatus(status),
        HttpRequestException or IOException => new("Unable to reach the provider. Check the base URL and connection.", true),
        _ => new("The provider returned an invalid response.")
    };
}
