using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.Creator;

public sealed partial class CreatorService
{
    /// <summary>Copy a guarded workspace file into the project's private media library.</summary>
    public async Task<CreatorProject> ImportAssetAsync(string projectId, string workspacePath,
        CancellationToken cancellationToken = default)
    {
        ProjectPath(projectId);
        byte[] bytes = await workspace.ReadBytesAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var source = workspacePath.Replace('\\', '/');
        return await StoreAssetAsync(projectId, Path.GetFileName(source), bytes, source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Import bytes chosen by the local user through a file picker.</summary>
    public Task<CreatorProject> AddAssetAsync(string projectId, string name, byte[] data,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        cancellationToken.ThrowIfCancellationRequested();
        if (data.Length > 32 * 1024 * 1024)
            throw new ArgumentException("An asset may be at most 32 MiB.");
        return StoreAssetAsync(projectId, name, data.ToArray(), null, cancellationToken);
    }

    private static void CheckAssetName(string name)
    {
        CheckText(name, 180, "asset name");
        if (name[0] is '.' or '~' || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new ArgumentException("Choose a plain file name without path components.");
    }

    private async Task<CreatorProject> StoreAssetAsync(string id, string name, byte[] bytes, string? source,
        CancellationToken token)
    {
        CheckAssetName(name);
        var (kind, mediaType) = Detect(name, bytes);
        string digest = Digest(bytes);
        var loaded = await LoadAsync(id, token).ConfigureAwait(false);
        var project = loaded.Project;
        var asset = project.Assets.FirstOrDefault(x => x.Sha256 == digest && x.MediaType == mediaType);
        bool added = asset == null;
        if (asset == null)
        {
            if (project.Assets.Length >= 256 || project.Assets.Sum(a => a.Size) + bytes.Length > 512L * 1024 * 1024)
                throw new InvalidOperationException("The project asset limit was reached.");
            asset = new(NewId(), name, kind, mediaType, bytes.Length, digest, source, DateTimeOffset.UtcNow);
            project = project with { Assets = [.. project.Assets, asset] };
        }
        if (project.SelectedAssetIds.Contains(asset.Id)) return project;
        string file = AssetPath(id, asset.Id);
        if (added)
            await store.WriteBytesAsync(file, bytes, token).ConfigureAwait(false);
        try
        {
            // File picker bytes have not passed the workspace's credential checks yet.
            if (added && source == null)
                await ReadMediaAsync(id, asset, token).ConfigureAwait(false);
            var content = project.Content with { SelectedAssetIds = [.. project.SelectedAssetIds, asset.Id] };
            return await PublishAsync(loaded with { Project = project }, content,
                $"Selected {asset.Name}", null, token).ConfigureAwait(false);
        }
        catch
        {
            if (added) store.DeleteFile(file);
            throw;
        }
    }

    public async Task<byte[]> ReadAssetAsync(string projectId, string assetId, CancellationToken cancellationToken = default)
    {
        var project = await GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        return await ReadMediaAsync(project.Id, Asset(project, assetId), cancellationToken).ConfigureAwait(false);
    }

    private static CreatorAsset Asset(CreatorProject project, string id) =>
        project.Assets.SingleOrDefault(x => x.Id == id) ?? throw new ArgumentException("Choose a project asset.");

    private async Task<byte[]> ReadMediaAsync(string projectId, CreatorAsset asset, CancellationToken token)
    {
        var data = await store.ReadBytesAsync(AssetPath(projectId, asset.Id), token).ConfigureAwait(false);
        if (asset.Size != data.Length || Digest(data) != asset.Sha256 || Detect(asset.Name, data) != (asset.Kind, asset.MediaType))
            throw new InvalidDataException("A Creator source changed or was corrupted after import.");
        return data;
    }

    private static (CreatorAssetKind Kind, string MediaType) Detect(string name, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > 32 * 1024 * 1024)
            throw new ArgumentException("Choose a nonempty asset no larger than 32 MiB.");
        string extension = Path.GetExtension(name).ToLowerInvariant();
        switch (extension)
        {
            case ".png" when bytes.Length >= 33 && bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                bytes.Slice(12, 4).SequenceEqual("IHDR"u8):
                uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
                uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
                if (width is 0 or > 16384 || height is 0 or > 16384 || (long)width * height > 36_000_000)
                    throw new ArgumentException("Choose an image with at most 36 megapixels.");
                return (CreatorAssetKind.Image, "image/png");
            case ".jpg" or ".jpeg" when bytes.Length > 10 && bytes.StartsWith(new byte[] { 255, 216, 255 }):
                return (CreatorAssetKind.Image, "image/jpeg");
            case ".webp" when bytes.Length > 20 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8):
                return (CreatorAssetKind.Image, "image/webp");
            case ".mp4" or ".mov" when bytes.Length >= 24 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8):
                return (CreatorAssetKind.Video, extension == ".mov" ? "video/quicktime" : "video/mp4");
            case ".webm" when bytes.Length > 32 && bytes.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }):
                return (CreatorAssetKind.Video, "video/webm");
            case ".wav" when bytes.Length > 44 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8):
                return (CreatorAssetKind.Audio, "audio/wav");
            case ".mp3" when bytes.Length > 32 && (bytes.StartsWith("ID3"u8) || bytes[0] == 255 && (bytes[1] & 224) == 224):
                return (CreatorAssetKind.Audio, "audio/mpeg");
            case ".md" or ".srt" or ".vtt" when bytes.Length <= 1024 * 1024:
                CheckText(new UTF8Encoding(false, true).GetString(bytes), 1024 * 1024, "text asset");
                return (CreatorAssetKind.Document, extension switch
                {
                    ".srt" => "application/x-subrip", ".vtt" => "text/vtt", _ => "text/markdown"
                });
            default:
                throw new ArgumentException("Unsupported media or content inconsistent with the asset extension.");
        }
    }

    private static string MediaName(CreatorAsset asset) => asset.Id + Path.GetExtension(asset.Name).ToLowerInvariant();
}
