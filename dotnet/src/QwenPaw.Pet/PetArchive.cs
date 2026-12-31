using System.Buffers.Binary;
using System.IO.Compression;

namespace QwenPaw.Pet;

// ZIPs are never extracted. Check the directory bounds before ZipArchive allocates its entry
// collection, then accept exactly the manifest and its declared image, plus parent folders.
internal static class PetArchive
{
    internal static async Task<(PetManifest Manifest, byte[] Sheet)> ReadAsync(
        byte[] source, string fallback, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateDirectory(source);
        using var buffer = new MemoryStream(source, writable: false);
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var directories = new List<string>();
        ZipArchiveEntry? manifest = null;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var folder = entry.FullName.EndsWith('/');
            var path = folder ? entry.FullName[..^1] : entry.FullName;
            PetManifest.ValidateRelative(path);
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (!names.Add(path) || entry.IsEncrypted || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || (unixType != 0 && unixType != (folder ? 0x4000 : 0x8000)))
                throw Invalid();
            if (folder)
            {
                if (entry.Length != 0)
                    throw Invalid();
                directories.Add(entry.FullName);
                continue;
            }
            files.Add(path, entry);
            if (entry.Name == "pet.json")
            {
                if (manifest is not null || path.Count(c => c == '/') > 1)
                    throw Invalid();
                manifest = entry;
            }
        }
        if (files.Count != 2 || manifest is null)
            throw Invalid();
        var prefix = manifest.FullName[..^"pet.json".Length];
        var bytes = await Content(manifest, PetPackage.MaximumManifestBytes, token).ConfigureAwait(false);
        var description = PetManifest.Parse(bytes, prefix.Length == 0 ? fallback : prefix[..^1]);
        var sheet = prefix + description.Sheet;
        if (!files.TryGetValue(sheet, out var image) ||
            directories.Any(dir => !sheet.StartsWith(dir, StringComparison.Ordinal)))
            throw Invalid();
        return (description, await Content(image, PetPackage.MaximumSheetBytes, token).ConfigureAwait(false));
    }

    private static async Task<byte[]> Content(ZipArchiveEntry entry, int maximum, CancellationToken token)
    {
        if (entry.Length <= 0 || entry.Length > maximum || entry.CompressedLength <= 0 ||
            entry.Length > Math.Max(1024, entry.CompressedLength * 200))
            throw Invalid();
        var data = new byte[(int)entry.Length];
        await using var stream = entry.Open();
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0 ||
            entry.Crc32 != PackageCrc.Compute(data))
            throw Invalid();
        return data;
    }

    private static void ValidateDirectory(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 22)
            throw Invalid();
        var trailer = bytes[^22..];
        if (U32(trailer) != 0x06054B50 || U32(trailer[4..]) != 0 || U16(trailer[20..]) != 0)
            throw Invalid();
        var count = U16(trailer[10..]);
        var size = U32(trailer[12..]);
        var offset = U32(trailer[16..]);
        if (count is < 2 or > 8 || count != U16(trailer[8..]) || size > 65536 ||
            (long)offset + size != bytes.Length - 22)
            throw Invalid();
        var records = bytes.Slice((int)offset, (int)size);
        var regions = new List<(long Start, long End)>();
        for (var i = 0; i < count; i++)
        {
            if (records.Length < 46 || U32(records) != 0x02014B50 || (U16(records[8..]) & ~0x080E) != 0 ||
                U16(records[10..]) is not (0 or 8) || U16(records[34..]) != 0)
                throw Invalid();
            var name = U16(records[28..]);
            var length = 46 + name + U16(records[30..]) + U16(records[32..]);
            var local = U32(records[42..]);
            if (name is 0 or > 257 || length > records.Length || (long)local + 30 > offset)
                throw Invalid();
            var header = bytes[(int)local..];
            var end = (long)local + 30 + name + U16(header[28..]) + U32(records[20..]);
            if (end > offset || U32(header) != 0x04034B50 || U16(header[26..]) != name ||
                U16(header[6..]) != U16(records[8..]) || U16(header[8..]) != U16(records[10..]) ||
                !header.Slice(30, name).SequenceEqual(records.Slice(46, name)) ||
                regions.Any(region => region.Start < end && local < region.End))
                throw Invalid();
            var descriptor = (U16(records[8..]) & 8) != 0;
            if (descriptor)
            {
                if (end + 12 > offset)
                    throw Invalid();
                var trailerOffset = (int)end;
                if (U32(bytes[trailerOffset..]) == 0x08074B50)
                    trailerOffset += 4;
                if (trailerOffset + 12 > offset ||
                    !bytes.Slice(trailerOffset, 12).SequenceEqual(records[16..28]))
                    throw Invalid();
                end = trailerOffset + 12;
            }
            else if (!header[14..26].SequenceEqual(records[16..28]))
                throw Invalid();
            regions.Add((local, end));
            records = records[length..];
        }
        long cursor = 0;
        foreach (var region in regions.OrderBy(r => r.Start))
        {
            if (region.Start != cursor)
                throw Invalid();
            cursor = region.End;
        }
        if (!records.IsEmpty || cursor != offset)
            throw Invalid();
    }

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private static InvalidDataException Invalid() =>
        new("Invalid pet ZIP. Use a single folder containing the manifest and one sprite sheet.");
}
