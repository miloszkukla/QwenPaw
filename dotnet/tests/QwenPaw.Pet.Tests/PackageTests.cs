using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Pet.Tests;

public sealed partial class PackageTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("pet-tests-");
    private const string Manifest = """{"id":"local","displayName":"雪豹","spritesheetPath":"sheet.webp"}""";
    private string ManifestPath => Path.Combine(root.FullName, "pet.json");
    private string SheetPath => Path.Combine(root.FullName, "sheet.webp");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] SnowpawBytes()
    {
        using var stream = PetPackage.LoadSnowpaw().OpenSpriteSheet();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private Task<PetPackage> Load() => PetPackage.LoadAsync(root.FullName, Token);

    [Fact]
    public async Task DirectoryReaderRetainsOnlyTheValidatedSnapshot()
    {
        File.WriteAllText(ManifestPath, Manifest);
        var original = SnowpawBytes();
        File.WriteAllBytes(SheetPath, original);
        var pet = await Load();
        Assert.Equal("local", pet.Id);
        Assert.Equal("雪豹", pet.DisplayName);
        Assert.Empty(pet.Description);
        Assert.Equal("sheet.webp", pet.SpriteSheetPath);
        File.Delete(ManifestPath);
        File.Delete(SheetPath);
        using var snapshot = pet.OpenSpriteSheet();
        var actual = new byte[snapshot.Length];
        await snapshot.ReadExactlyAsync(actual, Token);
        Assert.Equal(original, actual);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task MissingIdFallsBackToFolderNameAndNestedSheetCanBeRead()
    {
        Directory.CreateDirectory(Path.Combine(root.FullName, "assets"));
        File.WriteAllText(ManifestPath, """{"name":"Local pet","spritesheetPath":"assets/atlas.webp"}""", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(root.FullName, "assets", "atlas.webp"), SnowpawBytes());
        var pet = await Load();
        Assert.Equal(root.Name, pet.Id);
        Assert.Equal("Local pet", pet.DisplayName);
        Assert.Equal(PetPackage.LoadSnowpaw().SpriteSheetBytes, pet.SpriteSheetBytes);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"spritesheetPath":123}""")]
    [InlineData("""{"spritesheetPath":"x.webp","spritesheetPath":"y.webp"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","SpritesheetPath":"y.webp"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":null}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":" " }""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"../x"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"NUL"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"CON.data"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"COM8"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"id."}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"test\u0000x"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","displayName":"test\u202e"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","description":"bad\ud800"}""")]
    [InlineData("""{"spritesheetPath":"x.webp","meta":[[[[[[[[[[]]]]]]]]]]}""")]
    [InlineData("""{"spritesheetPath":"x.webp","id":"local",}""")]
    public async Task InvalidManifestIsRejectedBeforeOpeningAnySheet(string json)
    {
        File.WriteAllText(ManifestPath, json);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
    }

    [Theory]
    [InlineData("../other.webp")]
    [InlineData("images/../../other.webp")]
    [InlineData("images\\other.webp")]
    [InlineData("images//sheet.webp")]
    [InlineData("./sheet.webp")]
    [InlineData("~/.private.webp")]
    [InlineData("https://example.test/asset.webp")]
    [InlineData("file:///tmp/other.webp")]
    [InlineData("/tmp/asset.webp")]
    [InlineData("C:/tmp/asset.webp")]
    [InlineData("image.webp:other.webp")]
    [InlineData("sheet.html")]
    [InlineData("drawing.svg")]
    [InlineData(".private.webp")]
    [InlineData("NUL.webp")]
    [InlineData("x%2fy.webp")]
    [InlineData("a/b/c/d/e/sheet.webp")]
    public async Task InvalidRelativeNamesAndUntrustedExtensionsAreRejected(string path)
    {
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(new { spritesheetPath = path }));
        await Assert.ThrowsAsync<InvalidDataException>(Load);
    }

    [Theory]
    [InlineData("https://example.test/pet.zip")]
    [InlineData("//fileserver/example.zip")]
    [InlineData("\\\\server\\pet")]
    [InlineData("file:///etc")]
    [InlineData("bad\nname")]
    public async Task NonLocalInputsAreRejectedBeforeFileAccess(string source)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PetPackage.LoadAsync(source, Token));
    }

    [Fact]
    public async Task BoundsAreCheckedBeforeAllocation()
    {
        using (var file = File.Create(ManifestPath))
            file.SetLength(PetPackage.MaximumManifestBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        File.WriteAllText(ManifestPath, Manifest);
        using (var file = File.Create(SheetPath))
            file.SetLength(PetPackage.MaximumSheetBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        var path = Path.Combine(root.FullName, "oversize.zip");
        using (var file = File.Create(path))
            file.SetLength(PetPackage.MaximumArchiveBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => PetPackage.LoadAsync(path, Token));
    }

    [Fact]
    public async Task InvalidUtf8AndLargeFieldsAreRejected()
    {
        File.WriteAllBytes(ManifestPath, [123, 34, 128, 34, 58, 49, 125]);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(new { displayName = new string('x', 129), spritesheetPath = "x.webp" }));
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(new { description = new string('x', 513), spritesheetPath = "x.webp" }));
        await Assert.ThrowsAsync<InvalidDataException>(Load);
    }

    [Fact]
    public async Task CorruptAndTruncatedContainersCannotPassByClaimingTheCorrectSize()
    {
        File.WriteAllText(ManifestPath, Manifest);
        var bytes = SnowpawBytes();
        File.WriteAllBytes(SheetPath, bytes[..32]);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        var truncated = bytes[..50];
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(4), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(16), 30);
        File.WriteAllBytes(SheetPath, truncated);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        bytes[21] ^= 1;
        File.WriteAllBytes(SheetPath, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        File.WriteAllText(ManifestPath, """{"id":"local","spritesheetPath":"sheet.png"}""");
        File.WriteAllBytes(Path.Combine(root.FullName, "sheet.png"), SnowpawBytes());
        await Assert.ThrowsAsync<InvalidDataException>(Load);
    }

    [Fact]
    public async Task RejectedBeforeReadingSymbolicLinkFilesAndParents()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows test hosts may lack the symbolic-link privilege.
        var other = root.CreateSubdirectory("other");
        var copy = Path.Combine(other.FullName, "pet.json");
        var image = Path.Combine(other.FullName, "sheet.webp");
        File.WriteAllText(copy, Manifest);
        File.WriteAllBytes(image, SnowpawBytes());
        File.CreateSymbolicLink(ManifestPath, copy);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Load);
        File.Delete(ManifestPath);
        File.WriteAllText(ManifestPath, Manifest);
        File.CreateSymbolicLink(SheetPath, image);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Load);
        var alias = Path.Combine(root.FullName, "alias");
        Directory.CreateSymbolicLink(alias, other.FullName);
        File.WriteAllText(ManifestPath, """{"id":"local","spritesheetPath":"alias/sheet.webp"}""");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Load);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PetPackage.LoadAsync(alias, Token));
    }

    [Fact]
    public async Task CancellationPrecedesEvenMissingFileLookup()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PetPackage.LoadAsync("missing", source.Token));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    public void Dispose() => root.Delete(true);
}
