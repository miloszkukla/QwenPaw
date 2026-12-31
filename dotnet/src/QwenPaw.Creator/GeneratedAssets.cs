namespace QwenPaw.Creator;

public sealed partial class CreatorService
{
    /// <summary>Publish all approved outputs together without granting new sources to a linked chat.</summary>
    public async Task<IReadOnlyList<CreatorAsset>> AddGeneratedAsync(string id,
        IReadOnlyList<(string Name, string MediaType, byte[] Data)> output, CancellationToken token = default)
    {
        if (output is not { Count: >= 1 and <= 6 } || output.Sum(o => o.Data.LongLength) > 48L * 1024 * 1024)
            throw new ArgumentException("Choose up to six generated assets totaling at most 48 MiB.");
        var loaded = await LoadAsync(id, token).ConfigureAwait(false);
        var assets = loaded.Project.Assets.ToList();
        var result = new List<CreatorAsset>();
        var pending = new List<(CreatorAsset Asset, byte[] Data)>();
        foreach (var item in output)
        {
            token.ThrowIfCancellationRequested();
            CheckAssetName(item.Name);
            var (kind, type) = Detect(item.Name, item.Data);
            if (kind is not (CreatorAssetKind.Image or CreatorAssetKind.Video) || type != item.MediaType)
                throw new ArgumentException("The generated asset does not match the requested media type.");
            string hash = Digest(item.Data);
            var asset = assets.FirstOrDefault(x => x.Sha256 == hash && x.MediaType == type);
            if (asset == null)
            {
                asset = new(NewId(), item.Name, kind, type, item.Data.Length, hash, null, DateTimeOffset.UtcNow);
                assets.Add(asset);
                pending.Add((asset, item.Data));
            }
            else if (loaded.Project.Assets.Contains(asset))
                await ReadMediaAsync(id, asset, token).ConfigureAwait(false);
            result.Add(asset);
        }
        if (pending.Count == 0) return result;
        if (assets.Count > 256 || assets.Sum(a => a.Size) > 512L * 1024 * 1024)
            throw new InvalidOperationException("The project asset limit was reached.");
        var files = new List<string>();
        try
        {
            foreach (var item in pending)
            {
                string file = AssetPath(id, item.Asset.Id);
                await store.WriteBytesAsync(file, item.Data, token).ConfigureAwait(false);
                files.Add(file);
                await ReadMediaAsync(id, item.Asset, token).ConfigureAwait(false);
            }
            await SaveAsync(loaded with { Project = loaded.Project with { Assets = assets.ToArray() } }, token).ConfigureAwait(false);
            return result;
        }
        catch
        {
            foreach (var file in files) store.DeleteFile(file);
            throw;
        }
    }
}
