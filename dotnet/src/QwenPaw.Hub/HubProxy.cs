using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace QwenPaw.Hub;

public sealed partial class PawHub
{
    private const int MaxBody = 28 * 1024 * 1024;
    private static readonly string[] RequestHeaders = ["Accept", "If-Match", "If-None-Match", "X-Agent-Id", "Range"];
    private static readonly string[] ResponseHeaders =
    [
        "ETag", "X-QwenPaw-Run-Id", "X-QwenPaw-Chat-Id", "Retry-After", "Accept-Ranges"
    ];

    private static void ValidateProxyRequest(HttpRequest request)
    {
        if (request.ContentLength > MaxBody)
            throw new HubException(413, "body_too_large");
        if (request.Headers.ContainsKey("Upgrade") || request.Headers.ContainsKey("Content-Encoding"))
            throw new HubException(400, "unsupported_protocol");

        var path = request.Path;
        if (!path.StartsWithSegments("/api", out var rest) || !rest.HasValue ||
            rest.StartsWithSegments("/hub") || rest.StartsWithSegments("/auth") ||
            rest.StartsWithSegments("/remote-access"))
            throw new HubException(404, "unknown_operation");
        var value = rest.Value!;
        if (value.Contains('\\') || value.Contains("//", StringComparison.Ordinal) ||
            value.Split('/').Any(s => s is "." or "..") ||
            value.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("%2e", StringComparison.OrdinalIgnoreCase))
            throw new HubException(400, "invalid_api_path");
    }

    private static HttpRequestMessage Forward(HttpRequest request, HubProfileLease runtime)
    {
        var path = request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        var target = new Uri(runtime.Endpoint, path);
        if (!target.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            target.Authority != runtime.Endpoint.Authority || target.Scheme != Uri.UriSchemeHttp)
            throw new HubException(400, "invalid_api_path");

        var outbound = new HttpRequestMessage(new HttpMethod(request.Method), target);
        outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.ApiToken);
        foreach (var name in RequestHeaders)
            if (request.Headers.TryGetValue(name, out var values))
                outbound.Headers.TryAddWithoutValidation(name, values.ToArray());

        bool hasBody = request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody
            ?? (request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding"));
        if (hasBody)
        {
            outbound.Content = new Upload(request.Body, request.ContentLength);
            if (request.ContentType != null)
                outbound.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
        }
        return outbound;
    }

    private async Task ProxyAsync(HttpContext context)
    {
        var session = Session(context);
        using var access = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.Revoked);
        using var runtime = await Profiles.AcquireAsync(session.User.UserId, access.Token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(access.Token, runtime.Stopping);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();

        using var request = Forward(context.Request, runtime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        HttpResponseMessage upstream;
        try
        {
            upstream = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new HubException(504, "runtime_timeout");
        }
        catch (HttpRequestException ex) when (ex.GetBaseException() is BadHttpRequestException bad)
        {
            throw new HubException(bad.StatusCode, "invalid_request");
        }
        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using (upstream)
        {
            token.ThrowIfCancellationRequested();
            var response = context.Response;
            response.StatusCode = (int)upstream.StatusCode;
            foreach (var name in ResponseHeaders)
                if (upstream.Headers.TryGetValues(name, out var values))
                    response.Headers[name] = values.ToArray();
            foreach (var name in new[] { "Content-Type", "Content-Disposition", "Content-Range" })
                if (upstream.Content.Headers.TryGetValues(name, out var values))
                    response.Headers[name] = values.ToArray();

            response.Headers["X-Accel-Buffering"] = "no";
            await response.StartAsync(token);
            if (HttpMethods.IsHead(context.Request.Method) || response.StatusCode is 204 or 304)
                return;
            await using var stream = await upstream.Content.ReadAsStreamAsync(token);
            await CopyAsync(stream, response.Body, upload: false, token);
        }
    }

    // Stream from Kestrel without giving HttpClient ownership of the incoming request body.
    private sealed class Upload(Stream body, long? length) : HttpContent
    {
        protected override bool TryComputeLength(out long size)
        {
            size = length.GetValueOrDefault();
            return length.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            PawHub.CopyAsync(body, stream, upload: true, token);
    }

    private static async Task CopyAsync(Stream source, Stream destination, bool upload, CancellationToken token)
    {
        int remaining = MaxBody;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(), token);
                if (read == 0) break;
                if (upload && (remaining -= read) < 0)
                    throw new BadHttpRequestException("Request body exceeded the limit.", 413);
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                if (!upload) await destination.FlushAsync(token);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
