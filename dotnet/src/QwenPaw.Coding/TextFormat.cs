using System.Text;

namespace QwenPaw.Coding;

internal sealed class TextFormat
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly (Encoding Encoding, string Name)[] Formats =
    [
        (new UTF32Encoding(false, true, true), "UTF-32 LE"),
        (new UTF32Encoding(true, true, true), "UTF-32 BE"),
        (new UnicodeEncoding(false, true, true), "UTF-16 LE"),
        (new UnicodeEncoding(true, true, true), "UTF-16 BE"),
        (new UTF8Encoding(true, true), "UTF-8 BOM"),
        (Utf8, "UTF-8")
    ];

    private const byte Lf = 1, CrLf = 2, Cr = 3;
    private readonly Encoding encoding;
    private readonly byte[] separators;
    private readonly byte preferred;
    public string Name { get; }
    public string LineEnding { get; }

    private TextFormat(Encoding encoding, string name, string original)
    {
        this.encoding = encoding;
        Name = name;
        var breaks = new List<byte>();
        Span<int> counts = stackalloc int[4];
        counts.Clear();
        for (var i = 0; i < original.Length; i++)
        {
            if (original[i] is not ('\r' or '\n'))
                continue;
            var kind = original[i] == '\n' ? Lf : Cr;
            if (kind == Cr && i + 1 < original.Length && original[i + 1] == '\n')
            {
                kind = CrLf;
                i++;
            }
            counts[kind]++;
            breaks.Add(kind);
        }
        separators = breaks.ToArray();
        preferred = breaks.Count == 0 ? Lf : breaks[0];
        for (byte kind = Lf; kind <= Cr; kind++)
            if (counts[kind] > counts[preferred])
                preferred = kind;
        LineEnding = breaks.Count switch
        {
            0 => "None",
            _ when counts[preferred] != breaks.Count => "Mixed",
            _ => preferred switch { Cr => "CR", CrLf => "CRLF", _ => "LF" }
        };
    }

    internal static (TextFormat, string) Decode(byte[] bytes)
    {
        foreach (var (codec, name) in Formats)
        {
            if (!bytes.AsSpan().StartsWith(codec.Preamble))
                continue;
            try
            {
                var decoded = codec.GetString(bytes, codec.Preamble.Length, bytes.Length - codec.Preamble.Length);
                Validate(decoded);
                return (new TextFormat(codec, name, decoded), Normalize(decoded));
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Open a UTF-8 text file or a Unicode file with a byte order mark.");
            }
        }
        throw new InvalidDataException("Unsupported encoding.");
    }

    internal static byte[] New(string text)
    {
        Validate(text);
        return Encode(Utf8, text);
    }

    internal byte[] Edit(string original, string edited)
    {
        Validate(edited);
        var normalized = Normalize(edited);
        if (LineEnding != "Mixed")
        {
            string ending = preferred switch { Cr => "\r", CrLf => "\r\n", _ => "\n" };
            return Encode(encoding, normalized.Replace("\n", ending, StringComparison.Ordinal));
        }

        // Match unchanged leading and trailing sections without a quadratic line diff.
        // Reuse boundaries in the changed section and use the dominant style for new ones.
        int prefix = 0, suffixBreaks = 0;
        var shorter = Math.Min(original.Length, normalized.Length);
        while (prefix < shorter && original[prefix] == normalized[prefix])
            prefix++;
        for (var offset = 1; offset <= shorter - prefix && original[^offset] == normalized[^offset]; offset++)
            if (normalized[^offset] == '\n')
                suffixBreaks++;
        var total = normalized.AsSpan().Count('\n');
        var result = new StringBuilder(normalized.Length);
        var index = 0;
        foreach (var ch in normalized)
        {
            if (ch != '\n')
            {
                result.Append(ch);
                continue;
            }
            var kind = index >= total - suffixBreaks
                ? separators[separators.Length - (total - index)]
                : index < separators.Length - suffixBreaks ? separators[index] : preferred;
            result.Append(kind switch { Cr => "\r", CrLf => "\r\n", _ => "\n" });
            index++;
        }
        return Encode(encoding, result.ToString());
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static void Validate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > GitProject.MaximumTextBytes)
            throw TooLarge();
        foreach (var c in text)
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t' or '\f'))
                throw new InvalidDataException("This file contains binary data or unsupported control characters.");
    }

    private static byte[] Encode(Encoding codec, string text)
    {
        try
        {
            var count = codec.Preamble.Length + codec.GetByteCount(text);
            if (count > GitProject.MaximumTextBytes)
                throw TooLarge();
            var bytes = new byte[count];
            codec.Preamble.CopyTo(bytes);
            codec.GetBytes(text.AsSpan(), bytes.AsSpan(codec.Preamble.Length));
            return bytes;
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("Correct invalid Unicode characters before saving.");
        }
    }

    internal static InvalidDataException TooLarge() => new("The project text editor supports files up to 1 MiB.");
}
