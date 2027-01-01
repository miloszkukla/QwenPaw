using System.Globalization;
using System.Text.RegularExpressions;

namespace QwenPaw.ModelChecks;

internal sealed record Outcome(CapabilityStatus Capability, AvailabilityStatus Availability, string Message,
    bool Stop, int? HttpStatus = null, bool Live = true)
{
    internal ModelAvailability At(DateTimeOffset checkedAt) => new(Availability, Message, HttpStatus,
        Availability is AvailabilityStatus.RateLimited or AvailabilityStatus.TransientError or AvailabilityStatus.Unverified,
        checkedAt, Live ? "live" : "unverified");

    internal static Outcome Response(ModelProbe probe, bool observed)
    {
        if (!observed)
            return new(CapabilityStatus.Unknown, AvailabilityStatus.Unverified, probe switch
            {
                ModelProbe.Text => "No complete assistant text was observed.",
                ModelProbe.Tools => "The response did not contain exactly the expected tool call.",
                ModelProbe.Image => "The response did not identify the test image's color.",
                ModelProbe.Video => "The response did not identify the test video's color.",
                _ => "The response did not match the requested JSON object."
            }, probe == ModelProbe.Text, Live: false);

        return new(CapabilityStatus.Supported, AvailabilityStatus.Available, probe switch
        {
            ModelProbe.Text => "The model returned text.",
            ModelProbe.Tools => "The model requested the test tool with the expected arguments.",
            ModelProbe.Image => "The model identified the test image's color.",
            ModelProbe.Video => "The model identified the test video's color.",
            _ => "The model returned the requested JSON object."
        }, false);
    }

    internal static readonly Outcome Timeout = new(CapabilityStatus.Unknown, AvailabilityStatus.TransientError,
        "The model check timed out.", true, Live: false);
    internal static readonly Outcome Changed = new(CapabilityStatus.Unknown, AvailabilityStatus.Unverified,
        "The transport switched to a different provider or model.", true, Live: false);
    internal static readonly Outcome Limit = new(CapabilityStatus.Unknown, AvailabilityStatus.Unverified,
        "The response exceeded the diagnostic limit.", true, Live: false);
    internal static readonly Outcome Skipped = new(CapabilityStatus.Unknown, AvailabilityStatus.Unverified,
        "Skipped because an earlier check could not complete.", true, Live: false);

    private static readonly Regex Status = new(
        @"\b(?:status(?:[_ ]code)?\s*[=:]\s*|error\s+code\s*:\s*|http\s+)([1-5][0-9]{2})\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Mirror provider_model_availability.py. Use a provider's detail only for classification. Only
    // fixed diagnostic strings and a recognized HTTP status are allowed in the returned report.
    internal static Outcome Failure(ModelProbe probe, Exception error)
    {
        if (error is TimeoutException or OperationCanceledException) return Timeout;
        var raw = error.Message ?? "";
        string detail = raw[..Math.Min(raw.Length, 4096)].ToLowerInvariant();
        int? status = (int?)(error as HttpRequestException)?.StatusCode;
        if (status is not (>= 100 and < 600))
        {
            var match = Status.Match(detail);
            status = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        bool Has(params ReadOnlySpan<string> markers)
        {
            foreach (string marker in markers)
                if (detail.Contains(marker, StringComparison.Ordinal)) return true;
            return false;
        }

        if (status is 401 or 403 || error is UnauthorizedAccessException ||
            Has("unauthorized", "forbidden", "permission denied", "permission_denied", "access denied", "invalid api key",
                "incorrect api key", "authentication failed", "not activated", "not enabled", "无权限", "未开通"))
            return new(CapabilityStatus.Unknown, AvailabilityStatus.PermissionDenied,
                "The provider denied access. Check the selected account and model permissions.", true, status);

        if (status == 429 || Has("rate limit", "rate_limit", "too many requests", "请求过于频繁"))
            return new(CapabilityStatus.Unknown, AvailabilityStatus.RateLimited,
                "The provider rate limit was reached. Try again later.", true, status);

        bool incompatible = Has("unsupported model", "does not support chat", "not support chat",
            "chat completions is not supported", "chat completion is not supported", "incompatible api",
            "incompatible endpoint", "unsupported endpoint", "不支持对话", "不支持chat");
        if (status == 404 && !incompatible || Has("model not found", "model_not_found", "unknown model", "no such model",
            "model does not exist", "模型不存在", "模型已下线"))
            return new(CapabilityStatus.Unknown, AvailabilityStatus.ModelNotFound,
                "The requested model or endpoint could not be found.", true, status);

        if (status is >= 500 or 408 || Has("timed out", "timeout", "connection refused", "connection reset"))
            return new(CapabilityStatus.Unknown, AvailabilityStatus.TransientError,
                "The provider was unavailable or timed out.", true, status, status != null);

        if (incompatible)
            return new(probe == ModelProbe.Text ? CapabilityStatus.Unsupported : CapabilityStatus.Unknown,
                AvailabilityStatus.IncompatibleApi, "This model or endpoint does not accept the selected chat API.", true, status);

        bool unsupported = probe switch
        {
            ModelProbe.Tools => Has("does not support tools", "doesn't support tools", "does not support tool calling",
                "does not support function calling", "tool calling is not supported", "tool calls are not supported",
                "tool calling not supported", "tools not supported",
                "tools are not supported", "tool call is not supported", "function calling is not supported",
                "unsupported tool calling", "不支持工具", "不支持函数调用"),
            ModelProbe.Image => Has("does not support images", "does not support image input", "does not support vision",
                "does not support multimodal", "image input is not supported", "images are not supported",
                "vision is not supported", "image input not supported", "unsupported image input", "only supports text input", "不支持图片", "不支持图像"),
            ModelProbe.Video => !Has(" format", "codec", "encoding", "mime", "视频格式", "视频编码", "影片格式") &&
                (Has("does not support videos", "does not support video input", "does not support multimodal",
                    "video is not supported", "videos are not supported", "video input is not supported", "video inputs are not supported",
                    "video input not supported", "unsupported video input", "only supports text input", "不支持视频", "不支援影片") ||
                 detail.TrimEnd('.', ' ', '\n', '\r').EndsWith("does not support video", StringComparison.Ordinal)),
            ModelProbe.Structured => Has("does not support structured output", "structured output is not supported",
                "does not support json output", "json output is not supported", "不支持结构化输出"),
            _ => false
        };
        if (unsupported && status is null or 400 or 415 or 422)
            return new(CapabilityStatus.Unsupported, AvailabilityStatus.Unverified,
                "The provider explicitly rejected this capability.", false, status);

        bool setup = error is ArgumentException or NotSupportedException ||
            Has("api key environment variable", "openid", "sign-in", "sign in", "not configured", "must be configured");
        if (setup && status == null)
            return new(CapabilityStatus.Unknown, AvailabilityStatus.Unverified,
                "The provider configuration or sign-in needs attention.", true, Live: false);

        return new(CapabilityStatus.Unknown, AvailabilityStatus.TransientError,
            "The provider check was inconclusive. Verify the configuration and retry.",
            probe == ModelProbe.Text || status is not (400 or 415 or 422), status, status != null);
    }
}