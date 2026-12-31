using System.IO.Compression;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace QwenPaw.Documents;

/// <summary>Limits apply during decompression as well as after each PDF filter.</summary>
internal sealed class PdfFilters(CancellationToken token) : IFilterProvider
{
    private static readonly IFilterProvider Default = DefaultFilterProvider.Instance;
    private const int StreamLimit = 8 * 1024 * 1024;
    private long remaining = 32 * 1024 * 1024;
    private int count;

    private static InvalidDataException Unsafe() =>
        new("The PDF contains unsupported compression, encrypted or active content, or exceeds extraction limits.");

    private IReadOnlyList<IFilter> Wrap(IReadOnlyList<IFilter> filters) =>
        filters.Select(filter => (IFilter)new BoundedFilter(this, filter)).ToArray();

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => Wrap(Default.GetFilters(dictionary));
    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => Wrap(Default.GetNamedFilters(names));
    public IReadOnlyList<IFilter> GetAllFilters() => Wrap(Default.GetAllFilters());

    private sealed class BoundedFilter(PdfFilters owner, IFilter inner) : IFilter
    {
        public bool IsSupported => inner.IsSupported;

        public Memory<byte> Decode(Memory<byte> input, DictionaryToken dictionary, IFilterProvider provider, int index) =>
            owner.Decode(inner, input, dictionary, provider, index);
    }

    private Memory<byte> Decode(IFilter inner, Memory<byte> input, DictionaryToken dictionary,
        IFilterProvider provider, int index)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length > StreamLimit || ++count > 2048 || index > 3) throw Unsafe();
        Memory<byte> result;
        if (inner is FlateFilter)
        {
            using var compressed = new MemoryStream(input.ToArray(), writable: false);
            using var decompressor = new ZLibStream(compressed, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = decompressor.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Length + read > Math.Min(StreamLimit, remaining) ||
                    output.Length + read > 65536L + 180L * input.Length) throw Unsafe();
                output.Write(buffer, 0, read);
            }
            result = output.GetBuffer().AsMemory(0, (int)output.Length);
            if (dictionary.TryGet(NameToken.Create("DecodeParms"), out var parameters) ||
                dictionary.TryGet(NameToken.Create("DP"), out parameters))
            {
                // Only allow small, direct predictor dimensions. Never forward unvalidated image dimensions.
                if (parameters is not DictionaryToken options || options.Data.Any(pair =>
                    pair.Key is not ("Predictor" or "Colors" or "Columns" or "BitsPerComponent") ||
                    pair.Value is not NumericToken n || n.Data < 1 || n.Data > (pair.Key == "Columns" ? 8192 : 16)))
                    throw Unsafe();
                result = inner.Decode(input, dictionary, provider, index);
            }
        }
        else if (inner is Ascii85Filter or AsciiHexDecodeFilter)
        {
            if (input.Length > StreamLimit / 4) throw Unsafe();
            result = inner.Decode(input, dictionary, provider, index);
        }
        else throw Unsafe();
        if (result.Length > StreamLimit || (remaining -= result.Length) < 0) throw Unsafe();
        if (dictionary.TryGet(NameToken.Create("Type"), out var type) && type is NameToken { Data: "ObjStm" })
            CheckNames(result.Span);
        return result;
    }

    internal static void CheckNames(ReadOnlySpan<byte> data)
    {
        static int Hex(byte ch) => ch switch
        {
            >= 48 and <= 57 => ch - 48,
            >= 65 and <= 70 => ch - 55,
            >= 97 and <= 102 => ch - 87,
            _ => -1
        };
        Span<char> name = stackalloc char[32];
        while (!data.IsEmpty)
        {
            byte current = data[0];
            data = data[1..];
            if (current == '%')
            {
                int end = data.IndexOfAny((byte)'\r', (byte)'\n');
                if (end < 0) return;
                data = data[(end + 1)..];
                continue;
            }
            if (current == '(')
            {
                int depth = 1;
                while (depth > 0 && !data.IsEmpty)
                {
                    byte value = data[0];
                    data = data[1..];
                    if (value == '\\' && !data.IsEmpty) data = data[1..];
                    else if (value == '(') depth++;
                    else if (value == ')') depth--;
                }
                if (depth > 0) throw Unsafe();
                continue;
            }
            if (current == 's' && (data.StartsWith("tream\n"u8) || data.StartsWith("tream\r"u8)))
            {
                int end = data.IndexOf("endstream"u8);
                if (end < 0) throw Unsafe();
                data = data[(end + 9)..];
                continue;
            }
            if (current != '/') continue;
            int length = 0;
            while (length < name.Length && !data.IsEmpty)
            {
                byte c = data[0];
                if (c < 33 || c > 126 || "()<>[]{}/%"u8.Contains(c)) break;
                data = data[1..];
                if (c == '#' && data.Length >= 2 && Hex(data[0]) >= 0 && Hex(data[1]) >= 0)
                {
                    c = (byte)(Hex(data[0]) * 16 + Hex(data[1]));
                    data = data[2..];
                }
                name[length++] = (char)c;
            }
            if (name[..length] is "Encrypt" or "EmbeddedFiles" or "EmbeddedFile" or "FileAttachment" or "JavaScript"
                or "JS" or "Launch" or "SubmitForm" or "ImportData" or "RichMedia" or "XFA" or "GoToR" or "GoToE"
                or "Movie" or "Sound" or "Rendition" or "OpenAction" or "AA" or "AcroForm")
                throw Unsafe();
        }
    }
}
