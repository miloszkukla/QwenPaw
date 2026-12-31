using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Creator;

public sealed partial class CreatorService
{
    /// <summary>Export only published content. Pending proposals, private paths and earlier revisions stay in the store.</summary>
    public async Task<CreatorExport> ExportAsync(string projectId, CreatorExportFormat format = CreatorExportFormat.Bundle,
        CancellationToken cancellationToken = default)
    {
        var project = await GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var used = project.SelectedAssetIds.Concat(UsedIds(project.Timeline)).Distinct().Select(id => Asset(project, id)).ToArray();
        string name = $"creator-{project.Id}-v{project.Version}";
        switch (format)
        {
            case CreatorExportFormat.Timeline:
                return new(name + ".json", "application/json", Manifest(project, used), project.Version);
            case CreatorExportFormat.Subtitles:
                return new(name + ".srt", "application/x-subrip", Subtitles(project), project.Version);
            case CreatorExportFormat.Bundle:
                if (used.Sum(asset => asset.Size) > 128L * 1024 * 1024)
                    throw new InvalidOperationException("Reduce selected sources to 128 MiB before exporting a bundle.");
                using (var buffer = new MemoryStream())
                {
                    using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        async Task AddAsync(string path, byte[] data, CompressionLevel compression = CompressionLevel.Fastest)
                        {
                            var entry = archive.CreateEntry(path, compression);
                            entry.LastWriteTime = project.UpdatedAt;
                            await using var target = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                            await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                        }
                        await AddAsync("manifest.json", Manifest(project, used));
                        await AddAsync("script.md", Encoding.UTF8.GetBytes(project.Script));
                        await AddAsync("captions.srt", Subtitles(project));
                        foreach (var asset in used)
                        {
                            var data = await ReadMediaAsync(project.Id, asset, cancellationToken).ConfigureAwait(false);
                            await AddAsync("assets/" + MediaName(asset), data, CompressionLevel.NoCompression);
                        }
                    }
                    return new(name + ".zip", "application/zip", buffer.ToArray(), project.Version);
                }
            case CreatorExportFormat.Video:
                byte[] video = await RenderAsync(project, cancellationToken).ConfigureAwait(false);
                return new(name + ".mp4", "video/mp4", video, project.Version);
            default:
                throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static byte[] Manifest(CreatorProject project, CreatorAsset[] assets) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "qwenpaw.creator/1",
            project.Id, project.Version, project.Mode, project.Width, project.Height,
            project.Name, project.Goal, project.Script, project.DurationMs,
            project.Timeline, project.SelectedAssetIds,
            assets = assets.Select(x => new
            {
                x.Id, x.Name, x.Kind, x.MediaType, x.Size, x.Sha256, path = "assets/" + MediaName(x)
            })
        }, Json);

    private static byte[] Subtitles(CreatorProject project)
    {
        static string Stamp(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
        var srt = new StringBuilder();
        int position = 0, number = 0;
        foreach (var shot in project.Timeline)
        {
            int end = position + shot.DurationMs;
            if (!string.IsNullOrWhiteSpace(shot.Caption))
            {
                var lines = shot.Caption.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                srt.Append(++number).Append("\r\n").Append(Stamp(position)).Append(" --> ").Append(Stamp(end)).Append("\r\n");
                foreach (string line in lines)
                    srt.Append(WebUtility.HtmlEncode(line)).Append("\r\n");
                srt.Append("\r\n");
            }
            position = end;
        }
        return Encoding.UTF8.GetBytes(srt.ToString());
    }
}
