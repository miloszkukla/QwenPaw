using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace QwenPaw.Pet.Tests;

public sealed partial class PackageTests
{
    private string ArchivePath => Path.Combine(root.FullName, "local.zip");

    private void Archive(Action<ZipArchive> write)
    {
        using var output = File.Create(ArchivePath);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
        write(zip);
    }

    private static ZipArchiveEntry Put(ZipArchive zip, string name, byte[] bytes,
        CompressionLevel level = CompressionLevel.NoCompression)
    {
        var entry = zip.CreateEntry(name, level);
        using var output = entry.Open();
        output.Write(bytes);
        return entry;
    }

    private Task<PetPackage> LoadZip() => PetPackage.LoadAsync(ArchivePath, Token);

    [Theory]
    [InlineData("", CompressionLevel.NoCompression)]
    [InlineData("Snowpaw/", CompressionLevel.Fastest)]
    public async Task ArchiveReadsTheMatchedSheetWithoutExtractingAnyEntry(string prefix, CompressionLevel compression)
    {
        var original = SnowpawBytes();
        Archive(zip =>
        {
            if (prefix != "")
                zip.CreateEntry(prefix);
            Put(zip, prefix + "pet.json", Encoding.UTF8.GetBytes(Manifest), compression);
            Put(zip, prefix + "sheet.webp", original, compression);
        });
        var pet = await LoadZip();
        Assert.Equal("local", pet.Id);
        Assert.Equal("雪豹", pet.DisplayName);
        Assert.Equal(original.Length, pet.SpriteSheetBytes);
        Assert.Equal("local.zip", Assert.Single(root.EnumerateFileSystemInfos()).Name);
        File.Delete(ArchivePath);
        using var stream = pet.OpenSpriteSheet();
        var copy = new byte[stream.Length];
        await stream.ReadExactlyAsync(copy, Token);
        Assert.Equal(original, copy);
    }

    [Theory]
    [InlineData("../bad.webp")]
    [InlineData("a/../../bad.webp")]
    [InlineData("C:/bad.webp")]
    [InlineData("\\\\server\\bad.webp")]
    [InlineData("/bad.webp")]
    [InlineData("other.webp")]
    [InlineData("pet.json")]
    [InlineData("PET.JSON")]
    [InlineData("x/pet.json")]
    [InlineData("sheet.webp/")]
    public async Task DuplicateUnmatchedAndUnsafeArchiveNamesAreRejected(string second)
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, second, [1]);
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        Assert.Equal("local.zip", Assert.Single(root.EnumerateFileSystemInfos()).Name);
    }

    [Fact]
    public async Task ArchiveRejectsAdditionalPayloadsIncludingUnrelatedFolders()
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", [1]);
            Put(zip, "extra.js", [1]);
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", [1]);
            zip.CreateEntry("other/");
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        Archive(zip =>
        {
            for (var n = 0; n < 20; n++)
                Put(zip, $"entry-{n}", [1]);
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
    }

    [Theory]
    [InlineData(0xA1FF0000u)]
    [InlineData(0x11FF0000u)]
    [InlineData((uint)FileAttributes.ReparsePoint)]
    public async Task ArchiveLinksAndSpecialFilesAreRefusedEvenWithRealImageContent(uint attributes)
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            var entry = zip.CreateEntry("sheet.webp");
            entry.ExternalAttributes = unchecked((int)attributes);
            using var output = entry.Open();
            output.Write(SnowpawBytes());
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
    }

    [Fact]
    public async Task OversizedOrHighlyCompressedPayloadsAreRejectedBeforeInflation()
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", new byte[PetPackage.MaximumSheetBytes + 1], CompressionLevel.Fastest);
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", new byte[1_048_576], CompressionLevel.Optimal);
        });
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
    }

    [Fact]
    public async Task LocalAndCentralHeadersMustAgreeAndContentCrcIsVerified()
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", SnowpawBytes());
        });
        var original = File.ReadAllBytes(ArchivePath);
        var directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(original.Length - 6));
        foreach (var offset in new[] { 0, 6, 8, 14, 18, 22, 30, directory + 8, directory + 16, directory + 42, original.Length - 12 })
        {
            var damaged = original.ToArray();
            damaged[offset] ^= 1;
            File.WriteAllBytes(ArchivePath, damaged);
            await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        }
        var mismatched = original.ToArray();
        mismatched[14] ^= 1;
        mismatched[directory + 16] ^= 1;
        File.WriteAllBytes(ArchivePath, mismatched);
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
    }

    [Fact]
    public async Task TruncatedArchivesNeverWriteFilesOrExposeRawIndexingErrors()
    {
        Archive(zip =>
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", [1]);
        });
        var original = File.ReadAllBytes(ArchivePath);
        foreach (var cutoff in new[] { 1, 21, 22, 23, 45, 70, original.Length - 1 })
        {
            File.WriteAllBytes(ArchivePath, original[..cutoff]);
            await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
        }
        Assert.Equal("local.zip", Assert.Single(root.EnumerateFileSystemInfos()).Name);
    }

    [Fact]
    public async Task ZipDataDescriptorsFromSequentialWritersAreValidated()
    {
        using var buffer = new SequentialOutput();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Put(zip, "pet.json", Encoding.UTF8.GetBytes(Manifest));
            Put(zip, "sheet.webp", SnowpawBytes());
        }
        var encoded = buffer.ToArray();
        Assert.Equal(8, encoded[6] & 8);
        File.WriteAllBytes(ArchivePath, encoded);
        Assert.Equal("local", (await LoadZip()).Id);

        var directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(encoded.Length - 6));
        encoded[directory - 1] ^= 1;
        File.WriteAllBytes(ArchivePath, encoded);
        await Assert.ThrowsAsync<InvalidDataException>(LoadZip);
    }

    private sealed class SequentialOutput : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
