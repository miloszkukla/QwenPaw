namespace QwenPaw.Pet;

/// <summary>An immutable, validated local pet snapshot with no retained file handles.</summary>
public sealed class PetPackage
{
    public const int MaximumManifestBytes = 16 * 1024;
    public const int MaximumSheetBytes = 8 * 1024 * 1024;
    public const int MaximumArchiveBytes = 10 * 1024 * 1024;
    private static readonly Lazy<PetPackage> Snowpaw = new(LoadBundled);
    private static readonly SemaphoreSlim Readers = new(2, 2);
    private readonly byte[] sheet;

    public string Id { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public string SpriteSheetPath { get; }
    public int SpriteSheetBytes => sheet.Length;

    private PetPackage(PetManifest manifest, byte[] spriteSheet)
    {
        SpriteSheet.Validate(spriteSheet, manifest.Sheet);
        Id = manifest.Id;
        DisplayName = manifest.DisplayName;
        Description = manifest.Description;
        SpriteSheetPath = manifest.Sheet;
        sheet = spriteSheet;
    }

    /// <summary>Returns a fresh, read-only stream over the exact bytes that passed validation.</summary>
    public Stream OpenSpriteSheet() => new MemoryStream(sheet, writable: false);

    /// <summary>Loads the two existing Snowpaw resources embedded at build time.</summary>
    public static PetPackage LoadSnowpaw() => Snowpaw.Value;

    /// <summary>Reads an explicitly selected local package folder or ZIP. No files are installed.</summary>
    public static async Task<PetPackage> LoadAsync(string directory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = PetFiles.LocalPath(directory);
        await Readers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            PetManifest manifest;
            byte[] image;
            if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path))
            {
                var bytes = await PetFiles.ReadAsync(path, MaximumArchiveBytes, token).ConfigureAwait(false);
                (manifest, image) = await PetArchive.ReadAsync(bytes, Path.GetFileNameWithoutExtension(path), token)
                    .ConfigureAwait(false);
            }
            else
            {
                var bytes = await PetFiles.ReadAsync(Path.Combine(path, "pet.json"), MaximumManifestBytes, token)
                    .ConfigureAwait(false);
                manifest = PetManifest.Parse(bytes, Path.GetFileName(path));
                image = await PetFiles.ReadAsync(Path.Combine(path, manifest.Sheet), MaximumSheetBytes, token)
                    .ConfigureAwait(false);
            }
            // Decode from the same bounded snapshot that the host will render. The native
            // codec runs synchronously, so cancellation is checked on both sides of decoding.
            var result = await Task.Run(() => new PetPackage(manifest, image), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            Readers.Release();
        }
    }

    private static PetPackage LoadBundled()
    {
        var manifest = PetManifest.Parse(Resource("pet.json", MaximumManifestBytes), "snowpaw");
        if (manifest.Id != "snowpaw" || manifest.Sheet != "spritesheet.webp")
            throw new InvalidDataException("Invalid bundled pet manifest.");
        return new(manifest, Resource(manifest.Sheet, MaximumSheetBytes));
    }

    private static byte[] Resource(string name, int maximum)
    {
        using var stream = typeof(PetPackage).Assembly.GetManifestResourceStream("Snowpaw/" + name)
            ?? throw new InvalidDataException("A bundled pet resource is missing.");
        if (stream.Length < 1 || stream.Length > maximum)
            throw new InvalidDataException("Invalid bundled pet resource size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
