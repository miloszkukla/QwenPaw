using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Xunit;

namespace QwenPaw.Package.Tests;

public sealed class BundleTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("QwenPaw.package-test-");
    private string Input => _work.CreateSubdirectory("input").FullName;
    private Bundle New(Target target) => new(target, Path.Combine(_work.FullName, target.Name));

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-x64")]
    [InlineData("osx-arm64")]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    public void CompletePackageHasBothEntrypointsAndAChecksum(string rid)
    {
        var target = Target.From(rid);
        var bundle = New(target);
        var files = new List<string> { "QwenPaw.Scroll.dll", "System.Private.CoreLib.dll" };
        foreach (var library in new[] { "coreclr", "e_sqlite3", "SkiaSharp", "HarfBuzzSharp" })
            files.Add(target.Library(library));
        foreach (var name in new[] { "QwenPaw.Desktop", "qwenpaw" })
            files.AddRange([name + target.Suffix, name + ".dll", name + ".deps.json", name + ".runtimeconfig.json"]);
        foreach (string file in files)
            File.WriteAllBytes(Path.Combine(Input, file), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(Input, "QwenPaw.Scroll.pdb"), [42]);
        bundle.AddPublished(Input);
        bundle.AddPublished(Input);
        bundle.Validate();
        string archive = bundle.Archive(_work.FullName);
        using var stream = File.OpenRead(archive);
        Assert.Equal($"{Convert.ToHexStringLower(SHA256.HashData(stream))}  {Path.GetFileName(archive)}\n",
            File.ReadAllText(archive + ".sha256"));
        stream.Position = 0;
        var found = new HashSet<string>();
        if (target.Windows)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                Assert.StartsWith(target.Name + "/bin/", entry.FullName);
                Assert.True(found.Add(entry.Name));
            }
        }
        else
        {
            using var tar = new TarReader(new GZipStream(stream, CompressionMode.Decompress));
            string directory = target.Mac ? "/QwenPaw.app/Contents/MacOS/" : "/bin/";
            while (tar.GetNextEntry() is { } entry)
            {
                Assert.StartsWith(target.Name + directory, entry.Name);
                Assert.Equal(TarEntryType.RegularFile, entry.EntryType);
                var filename = Path.GetFileName(entry.Name);
                bool host = filename is "QwenPaw.Desktop" or "qwenpaw";
                Assert.Equal(host, entry.Mode.HasFlag(UnixFileMode.UserExecute));
                Assert.False(entry.Mode.HasFlag(UnixFileMode.OtherWrite));
                Assert.True(found.Add(filename));
            }
        }
        Assert.Equal(files.Order(), found.Order());
    }

    [Theory]
    [InlineData("XamlMcp.Avalonia.dll")]
    [InlineData("QwenPaw.Web.Tests.dll")]
    [InlineData("credentials.json")]
    [InlineData("chat.db")]
    [InlineData("local.gguf")]
    [InlineData(".env")]
    public void RefusesUnexpectedPublishContent(string file)
    {
        File.WriteAllBytes(Path.Combine(Input, file), [1]);
        var bundle = New(Target.From("linux-x64"));
        Assert.Throws<InvalidDataException>(() => bundle.AddPublished(Input));
    }

    [Fact]
    public void PartialOrConflictingPublishCannotBePacked()
    {
        string file = Path.Combine(Input, "shared.dll");
        File.WriteAllBytes(file, [1]);
        var bundle = New(Target.From("linux-x64"));
        bundle.AddPublished(Input);
        Assert.Throws<InvalidDataException>(bundle.Validate);
        File.WriteAllBytes(file, [2]);
        Assert.Throws<InvalidDataException>(() => bundle.AddPublished(Input));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(bundle.BinaryDirectory, "shared.dll")));
    }

    [Fact]
    public void RejectsExternalContentEvenWhenTheNameLooksLikeALibrary()
    {
        if (OperatingSystem.IsWindows()) return;
        var elsewhere = _work.CreateSubdirectory("elsewhere");
        File.WriteAllBytes(Path.Combine(elsewhere.FullName, "other.dll"), [1]);
        Directory.CreateSymbolicLink(Path.Combine(Input, "unexpected"), elsewhere.FullName);
        var bundle = New(Target.From("linux-x64"));
        Assert.Throws<InvalidDataException>(() => bundle.AddPublished(Input));
    }

    [Theory]
    [InlineData("../../output")]
    [InlineData("win-x86")]
    [InlineData("osx-any")]
    public void OnlyKnownTargetNamesAreAccepted(string rid) => Assert.Throws<ArgumentException>(() => Target.From(rid));

    public void Dispose() => _work.Delete(true);
}
