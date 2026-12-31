using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace QwenPaw.Documents.Tests;

internal static class PackageFixture
{
    internal static async Task<byte[]> Edit(string name, DocumentDraft draft, Action<ZipArchive> edit)
    {
        var source = await DocumentService.BuildAsync(name, draft, TestContext.Current.CancellationToken);
        using var buffer = new MemoryStream();
        buffer.Write(source);
        buffer.Position = 0;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true)) edit(zip);
        return buffer.ToArray();
    }

    internal static ZipArchiveEntry Add(ZipArchive zip, string path, string value)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(value));
        return entry;
    }

    internal static void Change(ZipArchive zip, string path, Action<XElement> update)
    {
        var entry = zip.GetEntry(path)!;
        XDocument parsed;
        using (var stream = entry.Open()) parsed = XDocument.Load(stream);
        update(parsed.Root!);
        using var output = entry.Open();
        output.SetLength(0);
        parsed.Save(output);
    }
}
