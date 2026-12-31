using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace QwenPaw.Package;

internal sealed record Target(string Rid)
{
    public static Target From(string rid) => rid is "linux-x64" or "linux-arm64" or "win-x64" or "win-arm64" or "osx-x64" or "osx-arm64"
        ? new Target(rid) : throw new ArgumentException($"Unsupported runtime identifier '{rid}'. Use --help for the list.");

    public bool Windows => Rid.StartsWith("win-", StringComparison.Ordinal);
    public bool Mac => Rid.StartsWith("osx-", StringComparison.Ordinal);
    public string Name => $"QwenPaw-{Rid}";
    public string Suffix => Windows ? ".exe" : "";
    public string Library(string name) => Windows ? $"{name}.dll" : $"lib{name}." + (Mac ? "dylib" : "so");
}

internal sealed class Bundle(Target target, string root)
{
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    public string BinaryDirectory { get; } = Path.Combine(root, target.Mac ? "QwenPaw.app/Contents/MacOS" : "bin");

    // Both apphosts share the same framework and business assemblies. A disagreement must never
    // be silently resolved by the order of the two publishes.
    public void AddPublished(string source)
    {
        foreach (string input in Files(source))
        {
            string relative = Path.GetRelativePath(source, input);
            string name = Path.GetFileName(input);
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("XamlMcp", StringComparison.OrdinalIgnoreCase) || name.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(name) is not (".dll" or ".exe" or ".dylib" or ".so") &&
                !name.EndsWith(".deps.json", StringComparison.Ordinal) && !name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal) &&
                name is not ("QwenPaw.Desktop" or "qwenpaw" or "createdump"))
                throw new InvalidDataException($"Unexpected file in release publish: {relative}.");
            if (_files.TryGetValue(relative, out string? previous))
            {
                if (previous != relative || Digest(input) != Digest(Path.Combine(BinaryDirectory, previous)))
                    throw new InvalidDataException($"Different files share a publish path: {relative}.");
                continue;
            }
            _files.Add(relative, relative);
            string destination = Path.Combine(BinaryDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(input, destination);
        }
    }

    public void Validate()
    {
        foreach (string name in new[] { "QwenPaw.Desktop", "qwenpaw" })
        {
            Require(name + target.Suffix);
            Require(name + ".dll");
            Require(name + ".runtimeconfig.json");
            Require(name + ".deps.json");
        }
        foreach (var library in new[] { "coreclr", "e_sqlite3", "SkiaSharp", "HarfBuzzSharp" })
            Require(target.Library(library));
        Require("System.Private.CoreLib.dll");
        Require("QwenPaw.Scroll.dll");

        void Require(string path)
        {
            if (!_files.ContainsKey(path) || new FileInfo(Path.Combine(BinaryDirectory, path)).Length == 0)
                throw new InvalidDataException($"Missing release component '{path}'.");
        }
    }

    public void AddMetadata(string source)
    {
        string tools = Path.Combine(source, "tools", "QwenPaw.Package");
        File.Copy(Path.Combine(source, "..", "LICENSE"), Path.Combine(root, "LICENSE"));
        File.Copy(Path.Combine(tools, "README.md"), Path.Combine(root, "README.md"));
        if (!target.Mac) return;
        string contents = Path.Combine(root, "QwenPaw.app", "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "Resources"));
        File.Copy(Path.Combine(tools, "Info.plist"), Path.Combine(contents, "Info.plist"));
        File.Copy(Path.Combine(source, "..", "scripts", "pack", "assets", "icon.icns"), Path.Combine(contents, "Resources", "icon.icns"));
    }

    public string Archive(string output)
    {
        Directory.CreateDirectory(output);
        string archive = Path.Combine(output, target.Name + (target.Windows ? ".zip" : ".tar.gz"));
        var temp = archive + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (target.Windows) ZipFile.CreateFromDirectory(root, stream, CompressionLevel.Optimal, includeBaseDirectory: true);
                else WriteTar(stream);
            }
            string checksum = Digest(temp);
            File.Move(temp, archive, overwrite: true);
            File.WriteAllText(archive + ".sha256", $"{checksum}  {Path.GetFileName(archive)}\n");
            return archive;
        }
        finally { File.Delete(temp); }
    }

    private void WriteTar(Stream stream)
    {
        using var gzip = new GZipStream(stream, CompressionLevel.Optimal);
        using var tar = new TarWriter(gzip);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string name = target.Name + "/" + Path.GetRelativePath(root, file).Replace('\\', '/');
            bool executable = Path.GetFileName(file) is "QwenPaw.Desktop" or "qwenpaw" or "createdump";
            using var data = File.OpenRead(file);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = executable ? (UnixFileMode)0x1ed : (UnixFileMode)0x1a4, // 0755, 0644 even when cross-publishing
                DataStream = data,
                ModificationTime = File.GetLastWriteTimeUtc(file)
            });
        }
    }

    private static IEnumerable<string> Files(string directory)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Link in publish output: {Path.GetFileName(path)}.");
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (string child in Files(path)) yield return child;
            }
            else yield return path;
        }
    }

    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
