using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace QwenPaw.Visual;

/// <summary>Decodes the frozen glyph data already shipped with QwenPaw. No script is evaluated.</summary>
internal sealed class GlyphAtlas
{
    private static readonly Lazy<GlyphAtlas>[] Atlases =
    [
        new(() => new("atlas-gray-native.ts", 8, 16)),
        new(() => new("atlas-gray-readable.ts", 6, 13)),
        new(() => new("atlas-gray.ts", 5, 8))
    ];

    internal static GlyphAtlas Get(VisualEffort effort) => Enum.IsDefined(effort)
        ? Atlases[(int)effort].Value : throw new ArgumentOutOfRangeException(nameof(effort));

    internal readonly record struct Glyph(int Offset, int Cells);
    private readonly Dictionary<int, Glyph> glyphs;
    internal int CellWidth { get; }
    internal int LineHeight { get; }
    internal int Columns => (1568 - 8) / CellWidth;
    internal int Rows => (728 - 8) / LineHeight;
    internal byte[] Coverage { get; }
    internal bool TryGet(int scalar, out Glyph glyph) => glyphs.TryGetValue(scalar, out glyph);
    internal Glyph this[char ch] => glyphs[ch];

    private GlyphAtlas(string file, int width, int height)
    {
        CellWidth = width;
        LineHeight = height;
        using var resource = typeof(GlyphAtlas).Assembly.GetManifestResourceStream("Visual/" + file)
            ?? throw new InvalidDataException("A Visual Compact glyph resource is missing.");
        var bytes = new byte[checked((int)resource.Length)];
        resource.ReadExactly(bytes);
        byte[] codes = Decode(bytes, "GRAY_CODEPOINTS");
        byte[] offsets = Decode(bytes, "GRAY_OFFSETS");
        byte[] wide = Decode(bytes, "GRAY_WIDE_FLAGS");
        Coverage = Decode(bytes, "GRAY_PIXELS");
        if (codes.Length != wide.Length * 4 || offsets.Length < codes.Length)
            throw new InvalidDataException("Invalid Visual Compact glyph table.");
        glyphs = new Dictionary<int, Glyph>(wide.Length);
        for (int i = 0; i < wide.Length; i++)
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(codes.AsSpan(i * 4));
            int offset = BinaryPrimitives.ReadInt32LittleEndian(offsets.AsSpan(i * 4));
            int cells = 1 + wide[i];
            if (cells > 2 || offset < 0 || offset > Coverage.Length - width * height * cells)
                throw new InvalidDataException("Invalid Visual Compact glyph offset.");
            glyphs.Add(value, new(offset, cells));
        }
    }

    private static byte[] Decode(Span<byte> source, string name)
    {
        byte[] header = Encoding.ASCII.GetBytes("const " + name + "_B64");
        int begin = source.IndexOf(header);
        if (begin < 0) throw new InvalidDataException("Missing glyph resource section.");
        var body = source[(begin + header.Length)..];
        int quote = body.IndexOf((byte)'"');
        if (quote < 0) throw new InvalidDataException("Missing glyph data.");
        body = body[(quote + 1)..];
        int end = body.IndexOf((byte)'"');
        if (end < 0 || Base64.DecodeFromUtf8InPlace(body[..end], out int written) != OperationStatus.Done)
            throw new InvalidDataException("Invalid glyph data.");
        return body[..written].ToArray();
    }
}
