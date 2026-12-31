using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Acp;

internal static class PromptBlocks
{
    internal static (string Text, Attachment[]? Files) Read(JsonElement args)
    {
        if (args.Field("prompt") is not { ValueKind: JsonValueKind.Array } blocks ||
            blocks.GetArrayLength() is 0 or > 1024)
            throw AcpException.Invalid();

        var text = new StringBuilder();
        var files = new List<Attachment>();
        long total = 0;
        foreach (var block in blocks.EnumerateArray())
        {
            var type = block.Required("type");
            switch (type)
            {
                case "text":
                    text.Append(block.Text("text") ?? throw AcpException.Invalid());
                    break;
                case "resource_link":
                    // A URI is a reference. It never grants file or network access.
                    text.AppendLine().Append(block.Required("name")).Append(" (")
                        .Append(block.Required("uri", 8192)).AppendLine(")");
                    break;
                case "resource":
                    var resource = block.Field("resource");
                    if (resource.Text("text") is { } embedded)
                        text.AppendLine().AppendLine(embedded);
                    else
                        File(resource, "blob", null);
                    break;
                case "image":
                case "audio":
                    File(block, "data", type + "/");
                    break;
                default:
                    throw AcpException.Invalid();
            }
            if (text.Length > 1_000_000)
                throw AcpException.Invalid();
        }
        var prompt = text.ToString();
        if (string.IsNullOrWhiteSpace(prompt) && files.Count == 0)
            throw AcpException.Invalid();
        return (prompt, files.Count == 0 ? null : files.ToArray());

        void File(JsonElement block, string key, string? prefix)
        {
            var mime = block.Required("mimeType", 128);
            var data = block.Text(key) ?? throw AcpException.Invalid();
            total += data.Length;
            if (files.Count >= 10 || total > 24 * 1024 * 1024 || data.Length == 0 ||
                prefix != null && !mime.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                mime.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '-' or '+')))
                throw AcpException.Invalid();
            try
            {
                if (Convert.FromBase64String(data).Length == 0)
                    throw AcpException.Invalid();
            }
            catch (FormatException)
            {
                throw AcpException.Invalid();
            }
            files.Add(new Attachment($"acp-{files.Count + 1}", mime, data));
        }
    }

    internal static object Media(Attachment file)
    {
        if (file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return new { type = "image", data = file.DataBase64, mimeType = file.MediaType };
        if (file.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            return new { type = "audio", data = file.DataBase64, mimeType = file.MediaType };
        return new
        {
            type = "resource",
            resource = new
            {
                uri = "attachment:///" + Uri.EscapeDataString(file.Name), mimeType = file.MediaType, blob = file.DataBase64
            }
        };
    }
}
