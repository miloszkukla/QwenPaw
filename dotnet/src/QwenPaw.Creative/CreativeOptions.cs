using System.Runtime.CompilerServices;
using QwenPaw.Web;

[assembly: InternalsVisibleTo("QwenPaw.Creative.Tests")]
[assembly: InternalsVisibleTo("QwenPaw.Host.Tests")]

namespace QwenPaw.Creative;

public enum CreativeProvider { GptImage2, QwenImage, Wan27 }

/// <summary>One trusted host configuration. The key is resolved by name only when a request is made.</summary>
public sealed record CreativeOptions(CreativeProvider Provider, string KeyVariable, string? BaseUrl = null,
    int? TimeoutSeconds = null, string? Ffmpeg = null, bool Silent = true)
{
    internal const string Generate = "/images/generations";
    internal const string Edit = "/images/edits";
    internal const string Qwen = "/services/aigc/multimodal-generation/generation";
    internal const string Wan = "/services/aigc/video-generation/video-synthesis";

    internal int Deadline => TimeoutSeconds ?? Provider switch
    {
        CreativeProvider.GptImage2 => 60,
        CreativeProvider.QwenImage => 120,
        _ => 600
    };

    public CreativeOptions Validate()
    {
        if (!Enum.IsDefined(Provider))
            throw new ArgumentOutOfRangeException(nameof(Provider));
        if (string.IsNullOrEmpty(KeyVariable) || KeyVariable.Length > 128 ||
            Core.ConnectorEnvironment.IsReserved(KeyVariable) ||
            !char.IsAsciiLetter(KeyVariable[0]) && KeyVariable[0] != '_' ||
            KeyVariable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new ArgumentException("Supply an API credential variable name.", nameof(KeyVariable));
        bool validTimeout = Provider switch
        {
            CreativeProvider.GptImage2 => Deadline is >= 10 and <= 300,
            CreativeProvider.QwenImage => Deadline is >= 30 and <= 600,
            _ => Deadline is >= 60 and <= 1800
        };
        if (!validTimeout)
            throw new ArgumentOutOfRangeException(nameof(TimeoutSeconds));
        _ = Root(out _);
        if (Provider == CreativeProvider.Wan27 && Silent)
            RequireFfmpeg();
        return this;
    }

    internal void RequireFfmpeg()
    {
        if (string.IsNullOrWhiteSpace(Ffmpeg) || !Path.IsPathFullyQualified(Ffmpeg) ||
            Ffmpeg is ['/' or '\\', '/' or '\\', ..] || !File.Exists(Ffmpeg) ||
            OperatingSystem.IsWindows() && !Ffmpeg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(Ffmpeg) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            throw new ArgumentException("Silent Wan output requires a trusted local FFmpeg executable.", nameof(Ffmpeg));
    }

    internal Uri Endpoint(string suffix)
    {
        var root = Root(out string? configured);
        if (configured != null && configured != suffix && !suffix.StartsWith("/tasks/", StringComparison.Ordinal))
            throw new ArgumentException("The selected endpoint is for a different operation.", nameof(BaseUrl));
        return new(root + suffix);
    }

    private string Root(out string? operation)
    {
        bool gpt = Provider == CreativeProvider.GptImage2;
        var raw = BaseUrl ?? (gpt ? "https://api.openai.com/v1" : "https://dashscope.aliyuncs.com/api/v1");
        if (raw.Length > 2048 || raw.Contains('?') || raw.Contains('%') ||
            raw.Split('/').Any(part => part is "." or "..") ||
            !CreativeUrls.TryPublic(raw, out var address) || address.Scheme != "https")
            throw new ArgumentException("Choose a public HTTPS API base without a query or credentials.", nameof(BaseUrl));
        string path = address.AbsolutePath.TrimEnd('/');
        operation = null;
        foreach (var suffix in new[] { Generate, Edit, Qwen, Wan })
        {
            if (!path.EndsWith(suffix, StringComparison.Ordinal))
                continue;
            if (gpt && suffix is not (Generate or Edit) || Provider == CreativeProvider.QwenImage && suffix != Qwen ||
                Provider == CreativeProvider.Wan27 && suffix != Wan)
                throw new ArgumentException("The endpoint does not match the selected provider.", nameof(BaseUrl));
            path = path[..^suffix.Length];
            operation = suffix;
            break;
        }
        if (path.Length == 0 && operation == null)
            path = gpt ? "/v1" : "/api/v1";
        return address.GetLeftPart(UriPartial.Authority) + path;
    }
}

internal static class CreativeUrls
{
    internal static bool TryPublic(string? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (string.IsNullOrEmpty(value) || value.Length > 4096 || value.Contains('#') ||
            value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        try
        {
            if (!PublicNetwork.IsPublic(uri))
                return false;
            var authority = value.AsSpan(value.IndexOf("://", StringComparison.Ordinal) + 3);
            int end = authority.IndexOfAny('/', '?');
            if ((end < 0 ? authority : authority[..end]).Contains('@'))
                return false;
            address = uri;
            return true;
        }
        catch (UriFormatException) { return false; }
    }

    internal static string Reference(string value) =>
        TryPublic(value, out var uri) ? uri.AbsoluteUri :
            throw new ArgumentException("Choose a public HTTP or HTTPS reference URL.");
}

/// <summary>Safe to display. No provider response, signed URL or native diagnostic is included.</summary>
public sealed class CreativeException(string message) : Exception(message);
