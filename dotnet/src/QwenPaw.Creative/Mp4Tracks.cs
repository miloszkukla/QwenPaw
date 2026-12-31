using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.Creative;

internal static class Mp4Tracks
{
    private readonly record struct Box(string Type, ReadOnlyMemory<byte> Payload);

    private static CreativeException Invalid() => new("The video has an invalid or unexpected MP4 track layout.");

    // Inspect only the bounded box hierarchy needed to identify tracks. No media samples are decoded here.
    internal static void Validate(ReadOnlyMemory<byte> bytes, bool silent)
    {
        if (bytes.Length is < 24 or > CreativeAsset.VideoLimit)
            throw Invalid();
        int remaining = 4096;
        var root = Boxes(bytes, ref remaining);
        if (root[0].Type != "ftyp" || root[0].Payload.Length < 8 ||
            !root.Any(b => b.Type == "mdat" && b.Payload.Length > 0))
            throw Invalid();
        var movie = Single(root, "moov");
        var tracks = Boxes(movie, ref remaining).Where(b => b.Type == "trak").ToArray();
        if (tracks.Length is < 1 or > 32 || silent && tracks.Length != 1)
            throw Invalid();
        bool video = false;
        foreach (var track in tracks)
        {
            var media = Single(Boxes(track.Payload, ref remaining), "mdia");
            var handler = Single(Boxes(media, ref remaining), "hdlr");
            if (handler.Length < 12)
                throw Invalid();
            video |= handler.Span[8..].StartsWith("vide"u8);
        }
        if (!video)
            throw Invalid();
    }

    private static ReadOnlyMemory<byte> Single(List<Box> boxes, string type)
    {
        ReadOnlyMemory<byte>? value = null;
        foreach (var item in boxes)
        {
            if (item.Type != type)
                continue;
            if (value != null)
                throw Invalid();
            value = item.Payload;
        }
        return value ?? throw Invalid();
    }

    private static List<Box> Boxes(ReadOnlyMemory<byte> bytes, ref int remaining)
    {
        var result = new List<Box>();
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < 8 || --remaining < 0)
                throw Invalid();
            int header = 8;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(bytes.Span);
            if (size == 1)
            {
                if (bytes.Length < 16)
                    throw Invalid();
                size = BinaryPrimitives.ReadUInt64BigEndian(bytes.Span[8..]);
                header = 16;
            }
            else if (size == 0)
                size = (ulong)bytes.Length;
            if (size < (ulong)header || size > (ulong)bytes.Length)
                throw Invalid();
            result.Add(new(Encoding.ASCII.GetString(bytes.Span.Slice(4, 4)), bytes.Slice(header, (int)size - header)));
            bytes = bytes[(int)size..];
        }
        return result;
    }
}
