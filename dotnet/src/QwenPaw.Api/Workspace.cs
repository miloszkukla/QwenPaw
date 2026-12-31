using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Workspace;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private WorkspaceService Files(HttpContext context)
    {
        if (Query(context, "root") is not (null or "project" or "workspace"))
            throw new Fault(400, "Only the selected agent's workspace is available.");
        return _workspace(Agent(context).Id);
    }

    private void MapWorkspace(RouteGroupBuilder group)
    {
        var workspace = group.MapGroup("/workspace");
        workspace.MapGet("/tree", (HttpContext context, string? path, int? cursor, int? limit) =>
        {
            var directory = string.IsNullOrEmpty(path) ? "." : path;
            var count = limit ?? 200;
            var start = cursor ?? 0;
            if (start < 0 || count is < 1 or > 500)
                throw new Fault(400, "Invalid page range.");
            var files = Files(context).ListFiles(directory);
            if (start > files.Count)
                throw new Fault(400, "Invalid directory cursor.");
            var page = files.Skip(start).Take(count).Select(f => new
            {
                f.Name,
                f.Path,
                f.Size,
                f.ModifiedAt,
                kind = f.IsDirectory ? "directory" : "file",
                preview_kind = f.IsDirectory ? null : PreviewKind(f.Path)
            }).ToArray();
            var more = page.Length + start < files.Count;
            return new
            {
                directory = directory == "." ? "" : directory,
                entries = page,
                has_more = more,
                next_cursor = more ? (start + page.Length).ToString() : null
            };
        });
        workspace.MapGet("/file-metadata", async (HttpContext context, string path) =>
        {
            var files = Files(context);
            var bytes = await files.ReadBytesAsync(path, context.RequestAborted);
            var parent = Path.GetDirectoryName(path);
            var entry = files.ListFiles(string.IsNullOrEmpty(parent) ? "." : parent)
                .FirstOrDefault(f => f.Name == Path.GetFileName(path));
            return new
            {
                path,
                size = bytes.Length,
                modified_at = entry?.ModifiedAt,
                etag = Tag(context, bytes),
                preview_kind = PreviewKind(path)
            };
        });
        workspace.MapGet("/file-content", ReadChunk);
        workspace.MapPut("/file-content", WriteFile);
        workspace.MapGet("/file-download", async (HttpContext context, string path) =>
        {
            var data = await Files(context).ReadBytesAsync(path, context.RequestAborted);
            return Results.File(data, "application/octet-stream", Path.GetFileName(path));
        });
        workspace.MapGet("/files", (HttpContext context) => Files(context).ListFiles()
            .Where(f => !f.IsDirectory && f.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Select(Markdown));
        workspace.MapGet("/files/{name}", (HttpContext context, string name) =>
            ReadMarkdown(context, Document(name)));
        workspace.MapPut("/files/{name}", (HttpContext context, string name, JsonElement body) =>
            WriteFile(context, Document(name), body));

        workspace.MapGet("/memory", (HttpContext context, string? section) =>
        {
            var prefix = Section(section);
            return Files(context).ListMemory()
                .Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal) ||
                    section is null && (f.Path == "MEMORY.md" || f.Path.StartsWith("digest/", StringComparison.Ordinal)))
                .Select(Markdown);
        });
        workspace.MapGet("/memory/{**path}", (HttpContext context, string path, string? section) =>
            ReadMarkdown(context, MemoryPath(path, section)));
        workspace.MapPut("/memory/{**path}", (HttpContext context, string path, string? section, JsonElement body) =>
            WriteFile(context, MemoryPath(path, section), body));
        workspace.MapGet("/memory-search", (HttpContext context, string q, int? limit) =>
            Files(context).SearchMemoryAsync(q, limit ?? 5, cancellationToken: context.RequestAborted));
    }

    private static string Document(string name) =>
        !name.Contains('/') && !name.Contains('\\') && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? name : throw new Fault(400, "Use a Markdown filename.");

    private static string Section(string? section) => section switch
    {
        null or "daily" => "memory/",
        "digest" => "digest/",
        _ => throw new Fault(400, "Expected daily or digest.")
    };

    private static string MemoryPath(string path, string? section)
    {
        if (path == "MEMORY.md" && section is null)
            return path;
        var prefix = Section(section);
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.Contains('\\'))
            throw new Fault(400, "Use a Markdown path.");
        if (path.StartsWith("digest/", StringComparison.Ordinal) || path.StartsWith("memory/", StringComparison.Ordinal))
        {
            if (section is not null && !path.StartsWith(prefix, StringComparison.Ordinal))
                throw new Fault(400, "The selected section does not match the path.");
            return path;
        }
        return prefix + path;
    }

    private static object Markdown(WorkspaceEntry file) => new
    {
        filename = file.Name,
        file.Path,
        file.Size,
        modified_time = file.ModifiedAt
    };

    private async Task<object> ReadMarkdown(HttpContext context, string path) =>
        new { content = await Files(context).ReadTextAsync(path, context.RequestAborted) };

    private static string PreviewKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => "image",
        ".mp3" or ".wav" or ".ogg" => "audio",
        ".mp4" or ".webm" => "video",
        ".pdf" => "pdf",
        ".md" or ".markdown" => "markdown",
        ".html" or ".htm" => "html",
        ".zip" or ".tar" or ".gz" or ".bin" => "binary",
        _ => "text"
    };

    private static string ETag(byte[] bytes) => '"' + Convert.ToHexString(SHA256.HashData(bytes)) + '"';

    private static string Tag(HttpContext context, byte[] bytes)
    {
        var tag = ETag(bytes);
        context.Response.Headers.ETag = tag;
        return tag;
    }

    private async Task<object> ReadChunk(HttpContext context, string path, int? offset, int? limit)
    {
        var data = await Files(context).ReadBytesAsync(path, context.RequestAborted);
        var start = offset ?? 0;
        if (limit is <= 0 || start < 0 || start > data.Length)
            throw new Fault(416, "Invalid byte range.");
        // Offsets and ETags refer to the original bytes. Advance both endpoints
        // through a split UTF-8 scalar so adjacent requests reconstruct the file.
        var end = Math.Min(data.Length, start + Math.Min(limit ?? 262144, 1048576));
        int Boundary(int index)
        {
            var initial = index;
            while (index < data.Length && (data[index] & 0xC0) == 0x80)
            {
                if (++index - initial > 3) throw new Fault(415, "The file is not UTF-8 text.");
            }
            return index;
        }
        start = Boundary(start);
        end = Boundary(Math.Max(end, start));
        return new
        {
            path,
            content = new UTF8Encoding(false, true).GetString(data, start, end - start),
            encoding = "utf-8",
            eof = end == data.Length,
            etag = Tag(context, data),
            limit = end - start,
            next_offset = end,
            offset = start,
            truncated = end < data.Length
        };
    }

    private async Task<object> WriteFile(HttpContext context, string path, JsonElement body)
    {
        var files = Files(context);
        var cancellation = context.RequestAborted;
        var content = Field(body, "content", 8388608) ?? throw new Fault(422, "Content must be a string.");
        if (context.Request.Headers.IfMatch is { Count: > 0 } expected)
        {
            byte[] data;
            try
            {
                data = await files.ReadBytesAsync(path, cancellation);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new Fault(409, "File removed on disk.");
            }
            if (expected.Count != 1 || expected[0] != ETag(data))
                throw new Fault(409, "File changed on disk.");
            await files.WriteTextIfUnchangedAsync(path, content, data, cancellation);
        }
        else
        {
            await files.WriteTextAsync(path, content, cancellation);
        }
        var written = await files.ReadBytesAsync(path, cancellation);
        return new { written = true, path, size = written.Length, etag = Tag(context, written) };
    }
}
