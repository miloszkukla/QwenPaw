using System.Security.Cryptography;

namespace QwenPaw.Market.Tests;

public sealed class PackageTests : MarketFixture
{
    [Fact]
    public async Task ArchiveIsPreviewedWithoutExtractionAndInstallsOnlyReviewedText()
    {
        byte[] zip = Zip(("release/SKILL.md", Instructions()), ("release/docs/intro.md", "Start here."),
            ("release/references/example.txt", "Example."), ("release/scripts/run.sh", "secret-script"),
            ("release/postinstall.exe", "installer"));
        string path = LocalPath("bundle.zip");
        await File.WriteAllBytesAsync(path, zip, Ct);
        var preview = await Market.PreviewArchiveAsync(path, Ct);

        Assert.Equal("notebook", preview.Name);
        Assert.Equal("Use for notes", preview.Description);
        Assert.Equal("1.0", preview.Version);
        Assert.False(preview.IsUpdate);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(zip)), preview.Sha256);
        Assert.Equal(["SKILL.md", "docs/intro.md", "references/example.txt"], preview.Files);
        Assert.Contains("Start here.", preview.Markdown);
        Assert.Contains("Example.", preview.Markdown);
        Assert.DoesNotContain("secret-script", preview.Markdown);
        Assert.Contains(preview.Warnings, x => x.Contains("scripts/run.sh"));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));

        var installed = Market.Install(preview);
        Assert.Equal(preview.Markdown, Workspace.ReadSkill(installed.Name));
        Assert.False(installed.Enabled);
        Assert.True(installed.Managed);
        Assert.False(installed.Modified);
        Assert.Single(Directory.GetFiles(Path.Combine(Workspace.Root, "skills", installed.Name)));
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("docs/../escape.md")]
    [InlineData("docs\\evil.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/absolute")]
    [InlineData("docs//file.md")]
    [InlineData("docs/key.pem")]
    [InlineData("docs/credentials.md")]
    [InlineData("docs/.env")]
    [InlineData("docs/CON.md")]
    [InlineData("docs/note:stream.md")]
    [InlineData("skill.md")]
    [InlineData("docs/hidden\u202e.md")]
    [InlineData("nested/SKILL.md")]
    public void RejectsUnsafeOrAmbiguousMembers(string path)
    {
        byte[] data = Zip(("SKILL.md", Instructions()), (path, "payload"));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(data));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));
    }

    [Theory]
    [InlineData(0xA000)]
    [InlineData(0x1000)]
    [InlineData(0x6000)]
    public void RejectsUnixLinksPipesAndDevices(int mode)
    {
        byte[] data = Package(("SKILL.md", "invalid"u8.ToArray(), 0), ("docs/ref", "target"u8.ToArray(), mode << 16));
        var error = Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(data));
        Assert.Contains("linked", error.Message);
    }

    [Fact]
    public void RejectsCaseAliasesAndMixedRoots()
    {
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(
            Zip(("SKILL.md", Instructions()), ("docs/File.md", "A"), ("docs/file.md", "B"))));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(
            Zip(("wrapper/SKILL.md", Instructions()), ("docs/file.md", "unrelated"))));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(Zip(("readme.md", "none"))));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive([0, 1, 2]));
    }

    [Fact]
    public void EnforcesTransferExpansionAndEntryLimits()
    {
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(new byte[8 * 1024 * 1024 + 1]));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(
            Zip(("SKILL.md", Instructions()), ("docs/bomb.md", new string('x', 240_000)))));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(
            Zip([("SKILL.md", Instructions()), .. Enumerable.Range(1, 256).Select(i => ($"file{i}", ""))])));
        Assert.Throws<InvalidDataException>(() => Market.PreviewMarkdown(Instructions(body: new string('a', 256 * 1024))));
    }

    [Fact]
    public void RestrictedTextInReferencesIsAlsoBlocked()
    {
        byte[] zip = Zip(("SKILL.md", Instructions()), ("references/guide.md", "api_key = example-only"));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(zip));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(Package(("SKILL.md", [0xff], 0))));
        Assert.Throws<InvalidDataException>(() => Market.PreviewMarkdown(Instructions(body: "hide\u202eexe")));
        Assert.Throws<InvalidDataException>(() => Market.PreviewMarkdown(Instructions(body: "binary\0text")));
    }

    [Theory]
    [InlineData("No front matter")]
    [InlineData("---\nname: my-skill\ndescription: missing end")]
    [InlineData("---\nname: one\nname: two\ndescription: conflict\n---\nbody")]
    [InlineData("---\nname: my-skill\n---\nbody")]
    [InlineData("---\ndescription: missing name\n---\nbody")]
    [InlineData("---\nname: my-skill\ndescription: missing body\n---")]
    public void RequiresUnambiguousFrontMatterAndBody(string markdown) =>
        Assert.Throws<InvalidDataException>(() => Market.PreviewMarkdown(markdown));

    [Fact]
    public async Task LocalPickerHonorsCancellation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Market.PreviewArchiveAsync(LocalPath("absent.zip"), new CancellationToken(canceled: true)));
    }
}
