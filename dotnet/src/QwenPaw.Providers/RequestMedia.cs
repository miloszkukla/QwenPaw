using System.Buffers.Text;
using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Providers;

internal static class RequestMedia
{
    private const int FileLimit = 2 * 1024 * 1024;
    private const int RequestLimit = 8 * 1024 * 1024;

    // Apply QwenPaw's media budgets to a wire-only copy, preferring the newest attachments.
    internal static ChatMessage[] Prepare(IReadOnlyList<ChatMessage> history, ProviderKind protocol)
    {
        var result = history.ToArray();
        var remaining = RequestLimit;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = result.Length - 1; i >= 0; i--)
        {
            var message = result[i];
            if (message.Attachments is not { Length: > 0 } attachments)
                continue;
            var text = new StringBuilder(message.Text);
            var media = new List<Attachment>();
            foreach (var file in attachments)
            {
                var mime = file.MediaType.ToLowerInvariant();
                if (file.DataBase64.Length > (FileLimit + 2) / 3 * 4
                    || !Base64.IsValid(file.DataBase64, out var length) || length > FileLimit || length > remaining)
                    text.Append($"\n[Attachment omitted due to size or encoding: {file.Name}]");
                else if (mime.StartsWith("text/", StringComparison.Ordinal)
                         || mime is "application/json" or "application/xml" or "application/yaml")
                {
                    text.Append($"\n[Attachment: {file.Name}]\n");
                    text.Append(Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64)));
                    remaining -= length;
                }
                else if (message.Role != Role.User || !CanSend(mime, protocol))
                    text.Append($"\n[Unsupported attachment: {file.Name} ({mime})]");
                else if (!seen.Add(file.DataBase64))
                    text.Append($"\n[Duplicate attachment: {file.Name}]");
                else
                {
                    media.Add(file with { MediaType = mime });
                    remaining -= length;
                }
            }
            result[i] = message with { Text = text.ToString(), Attachments = media.ToArray() };
        }
        return result;
    }

    private static bool CanSend(string mime, ProviderKind protocol) => mime switch
    {
        "image/png" or "image/jpeg" or "image/gif" or "image/webp" => true,
        "application/pdf" => protocol is ProviderKind.Responses or ProviderKind.Anthropic or ProviderKind.Gemini,
        "audio/mpeg" or "audio/mp3" or "audio/wav" or "audio/x-wav" =>
            protocol is ProviderKind.OpenAI or ProviderKind.Gemini,
        "video/mp4" or "video/webm" or "audio/ogg" or "audio/flac" => protocol == ProviderKind.Gemini,
        _ => false
    };

    internal static object Part(Attachment file, ProviderKind protocol)
    {
        var mime = file.MediaType;
        var data = file.DataBase64;
        var url = $"data:{mime};base64,{data}";
        return protocol switch
        {
            ProviderKind.Anthropic => new
            {
                type = mime == "application/pdf" ? "document" : "image",
                source = new { type = "base64", media_type = mime, data }
            },
            ProviderKind.Gemini => new { inlineData = new { mimeType = mime, data } },
            ProviderKind.Responses when mime == "application/pdf" =>
                new { type = "input_file", filename = file.Name, file_data = url },
            ProviderKind.Responses => new { type = "input_image", image_url = url },
            ProviderKind.OpenAI when mime.StartsWith("audio/", StringComparison.Ordinal) =>
                new { type = "input_audio", input_audio = new { data, format = mime.EndsWith("wav") ? "wav" : "mp3" } },
            _ => new { type = "image_url", image_url = new { url } }
        };
    }
}
