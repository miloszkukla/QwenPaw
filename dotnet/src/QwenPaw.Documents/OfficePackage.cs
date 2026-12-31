using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace QwenPaw.Documents;

/// <summary>Validate the complete OPC container before exposing any text from it.</summary>
internal sealed class OfficePackage
{
    private readonly Dictionary<string, XDocument> xml = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, (string Kind, string Target)>> links = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> entries = new(StringComparer.OrdinalIgnoreCase);
    private int nodes;
    internal string Main { get; }

    private const int PartLimit = 8 * 1024 * 1024;
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) == 1 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
        return crc;
    }).ToArray();

    private static InvalidDataException Unsafe() =>
        new("The Office package contains unsupported, unsafe or malformed content.");

    internal OfficePackage(byte[] bytes, string extension, CancellationToken token)
    {
        CheckDirectory(bytes);
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count is 0 or > 2048) throw Unsafe();
        long sum = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            bool folder = path.EndsWith('/');
            string name = folder ? path[..^1] : path;
            int unix = (entry.ExternalAttributes >> 16) & 0xf000;
            if (entry.IsEncrypted || unix is not (0 or 0x8000 or 0x4000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                !SafeName(name) || !entries.Add(name) || entry.Length > PartLimit ||
                (sum += entry.Length) > 32L * 1024 * 1024 || entry.Length > 65_536 + 180 * entry.CompressedLength)
                throw Unsafe();
            if (folder)
            {
                if (entry.Length != 0) throw Unsafe();
                continue;
            }

            string type = Path.GetExtension(path).ToLowerInvariant();
            if (type is not (".xml" or ".rels" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tiff"
                or ".tif" or ".emf" or ".wmf" or ".webp")) throw Unsafe();
            byte[] data = new byte[entry.Length];
            using (var stream = entry.Open())
            {
                stream.ReadExactly(data);
                if (stream.ReadByte() != -1) throw Unsafe();
            }
            uint crc = uint.MaxValue;
            foreach (byte value in data) crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
            if (~crc != entry.Crc32) throw Unsafe();
            if (type is ".xml" or ".rels") xml.Add(path, ReadXml(data, token));
        }

        foreach (var part in xml.Where(x => x.Key.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
            ReadLinks(part.Key, part.Value);
        Main = Targets("", "officeDocument").SingleOrDefault() ?? throw Unsafe();
        string mainType = extension switch
        {
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml",
            _ => throw Unsafe()
        };
        var types = Part("[Content_Types].xml");
        if (types.Root?.Name.LocalName != "Types" || !types.Root.Elements().Any(item =>
            item.Name.LocalName == "Override" && item.Attribute("PartName")?.Value == "/" + Main &&
            item.Attribute("ContentType")?.Value == mainType))
            throw Unsafe();
        foreach (var item in types.Root.Elements())
        {
            string content = item.Attribute("ContentType")?.Value.ToLowerInvariant() ?? "";
            if (content.Contains("macroenabled") || content.Contains("vbaproject") || content.Contains("activex")
                || content.Contains("oleobject") || content.Contains("externallink")) throw Unsafe();
        }
    }

    // Cap the central directory before ZipArchive allocates an entry and path string per record.
    private static void CheckDirectory(byte[] data)
    {
        if (!data.AsSpan().StartsWith("PK\x03\x04"u8)) throw Unsafe();
        int tail = data.AsSpan().LastIndexOf("PK\x05\x06"u8);
        if (tail < 4 || data.Length - tail < 22) throw Unsafe();
        int U16(int position) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position));
        int I32(int position) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
        int count = U16(tail + 10);
        int start = I32(tail + 16);
        if (U16(tail + 4) != 0 || U16(tail + 6) != 0 || U16(tail + 8) != count || count is 0 or > 2048 ||
            start < 4 || start >= tail || I32(tail + 12) != tail - start || U16(tail + 20) != data.Length - tail - 22)
            throw Unsafe();
        int p = start;
        for (int i = 0; i < count; i++)
        {
            if (tail - p < 46 || !data.AsSpan(p).StartsWith("PK\x01\x02"u8)) throw Unsafe();
            int name = U16(p + 28);
            int local = I32(p + 42);
            if (name is 0 or > 2048 || tail - p < 46 + name || local < 0 || local > start - 30 - name ||
                !data.AsSpan(local).StartsWith("PK\x03\x04"u8) || U16(local + 26) != name ||
                U16(local + 6) != U16(p + 8) || U16(local + 8) != U16(p + 10) ||
                U16(p + 10) is not (0 or 8) || !data.AsSpan(local + 30, name).SequenceEqual(data.AsSpan(p + 46, name)))
                throw Unsafe();
            p += 46 + name + U16(p + 30) + U16(p + 32);
        }
        if (p != tail) throw Unsafe();
    }

    private static bool SafeName(string name) =>
        name.Length is > 0 and <= 512 && name.IndexOfAny(['\\', ':', '%', '?', '#']) < 0 && !name.Any(char.IsControl) &&
        name.Split('/').All(segment => segment is not ("" or "." or "..") && !segment.EndsWith(' ') &&
            !segment.EndsWith('.') && segment.ToLowerInvariant() is not ("embeddings" or "activex" or "externallinks"
                or "customui" or "vbaproject" or "macros" or "connections.xml"));

    private XDocument ReadXml(byte[] bytes, CancellationToken token)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = PartLimit,
            MaxCharactersFromEntities = 1024,
            IgnoreComments = true
        };
        using var input = new MemoryStream(bytes, writable: false);
        using (var reader = XmlReader.Create(input, settings))
        {
            while (reader.Read())
            {
                if ((nodes & 1023) == 0) token.ThrowIfCancellationRequested();
                nodes += 1 + reader.AttributeCount;
                if (nodes > 600_000 || reader.Depth > 80 || reader.AttributeCount > 128 ||
                    reader.NodeType == XmlNodeType.ProcessingInstruction) throw Unsafe();
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName.ToLowerInvariant() is "oleobject" or "externalreferences" or "script"
                    or "attachedtemplate" or "altchunk" or "activex" or "control" or "ddelink" or "externalbook")
                    throw Unsafe();
            }
        }
        input.Position = 0;
        using var parsed = XmlReader.Create(input, settings);
        var document = XDocument.Load(parsed, LoadOptions.PreserveWhitespace);
        var instructions = new System.Text.StringBuilder();
        foreach (var node in document.Descendants())
        {
            switch (node.Name.LocalName)
            {
                case "instrText":
                    if (node.HasElements) throw Unsafe();
                    instructions.Append(node.Value);
                    break;
                case "fldSimple":
                    instructions.Append(node.Attributes().FirstOrDefault(a => a.Name.LocalName == "instr")?.Value);
                    break;
                case "f":
                    if (node.HasElements || node.Value.Length > 8192) throw Unsafe();
                    string formula = string.Concat(node.Value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
                    if (formula.Contains('|') || formula.Contains("WEBSERVICE(") || formula.Contains("HYPERLINK(") ||
                        formula.Contains("RTD(") || formula.Contains("EXEC(") || formula.Contains("CALL("))
                        throw Unsafe();
                    break;
            }
        }
        if (instructions.Length > 0)
        {
            string fields = instructions.ToString().ToUpperInvariant();
            if (fields.Contains("DDE") || fields.Contains("INCLUDETEXT") || fields.Contains("INCLUDEPICTURE")
                || fields.Contains("DATABASE") || fields.Contains("MACROBUTTON") || fields.Contains("LINK "))
                throw Unsafe();
        }
        return document;
    }

    private void ReadLinks(string path, XDocument document)
    {
        string owner = "";
        if (!path.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase))
        {
            int marker = path.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) owner = path[..(marker + 1)] + path[(marker + 7)..^5];
            else if (path.StartsWith("_rels/", StringComparison.OrdinalIgnoreCase)) owner = path[6..^5];
            else throw Unsafe();
            if (!entries.Contains(owner)) throw Unsafe();
        }
        if (document.Root?.Name.LocalName != "Relationships") throw Unsafe();
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var item in document.Root.Elements())
        {
            string id = item.Attribute("Id")?.Value ?? "";
            string kind = item.Attribute("Type")?.Value.Split('/').Last() ?? "";
            string target = item.Attribute("Target")?.Value ?? "";
            if (item.Name.LocalName != "Relationship" || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(kind) ||
                item.Attribute("TargetMode")?.Value is not (null or "Internal") || target.Length is 0 or > 512 ||
                target.StartsWith("//", StringComparison.Ordinal) || target.IndexOfAny([':', '\\', '%', '?', '#']) >= 0 ||
                kind.ToLowerInvariant() is "oleobject" or "package" or "vbaproject" or "control" or "externallink" or "attachedtemplate")
                throw Unsafe();
            var parts = target.StartsWith('/') ? new List<string>() : owner.Split('/').SkipLast(1).ToList();
            foreach (string segment in target.Split('/'))
            {
                if (segment is "" or ".") continue;
                if (segment == "..")
                {
                    if (parts.Count == 0) throw Unsafe();
                    parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(segment);
            }
            string destination = string.Join('/', parts);
            if (!entries.Contains(destination) || !map.TryAdd(id, (kind, destination))) throw Unsafe();
        }
        if (!links.TryAdd(owner, map)) throw Unsafe();
    }

    internal XDocument Part(string path) => xml.TryGetValue(path, out var document) ? document : throw Unsafe();

    internal IEnumerable<string> Targets(string owner, string kind) => links.TryGetValue(owner, out var map)
        ? map.Values.Where(link => link.Kind == kind).Select(link => link.Target) : [];

    internal string Resolve(string owner, string kind, string id) =>
        links.TryGetValue(owner, out var map) && map.TryGetValue(id, out var link) && link.Kind == kind
            ? link.Target : throw Unsafe();
}
