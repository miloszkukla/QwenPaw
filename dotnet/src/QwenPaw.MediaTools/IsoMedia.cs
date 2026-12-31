using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.MediaTools;

internal static partial class MediaFormat
{
    private static MediaDetails IsoMedia(byte[] bytes, string extension, CancellationToken token) =>
        new IsoReader(bytes, token).Read(extension);

    // Check ordinary self-contained ISO Base Media files. Avoid resolving external data references.
    private sealed class IsoReader(byte[] bytes, CancellationToken token)
    {
        private readonly record struct Box(string Type, int Start, int End);
        private int boxes;
        private int samples;

        internal MediaDetails Read(string extension)
        {
            var top = Children(new("", 0, bytes.Length));
            Require(top.Count >= 3 && top[0].Type == "ftyp" &&
                top.All(b => b.Type is "ftyp" or "free" or "skip" or "wide" or "moov" or "mdat"));
            var brands = Body(One(top, "ftyp"));
            Require(brands.Length >= 8 && brands.Length % 4 == 0 &&
                Encoding.ASCII.GetString(brands[..4]) is "isom" or "iso2" or "iso3" or "iso4" or "iso5" or
                    "iso6" or "iso7" or "iso8" or "iso9" or "mp41" or "mp42" or "M4V " or "M4A " or
                    "avc1" or "qt  " or "MSNV");
            var media = One(top, "mdat");
            Require(media.Start < media.End);
            var movie = Children(One(top, "moov"));
            Require(movie.All(b => b.Type is "mvhd" or "trak" or "udta" or "meta" or "free" or "iods"));
            double duration = Duration(Body(One(movie, "mvhd")));
            int tracks = 0, width = 0, height = 0, channels = 0;
            foreach (var track in movie.Where(b => b.Type == "trak"))
            {
                Require(++tracks <= 8);
                var stream = Children(One(Children(track), "mdia"));
                var handler = Body(One(stream, "hdlr"));
                Require(handler.Length >= 12);
                bool video = handler[8..].StartsWith("vide"u8);
                Require(video || handler[8..].StartsWith("soun"u8));
                Duration(Body(One(stream, "mdhd")));

                var info = Children(One(stream, "minf"));
                var references = One(Children(One(info, "dinf")), "dref");
                Require(Body(references).Length >= 8 && Big32(Body(references)[4..]) == 1);
                var urls = Children(references, 8);
                Require(urls.Count == 1 && urls[0].Type == "url " && Body(urls[0]).Length == 4 &&
                    Big32(Body(urls[0])) == 1);

                var table = Children(One(info, "stbl"));
                var descriptions = One(table, "stsd");
                Require(Body(descriptions).Length >= 8 && Big32(Body(descriptions)[4..]) == 1);
                var codecs = Children(descriptions, 8);
                Require(codecs.Count == 1);
                var codec = codecs[0];
                var spec = Body(codec);
                Require(spec.Length >= 8 && Big16(spec[6..]) == 1);
                if (video)
                {
                    Require(spec.Length >= 78 && codec.Type is "avc1" or "avc3" or "hvc1" or "hev1" or
                        "av01" or "vp09" or "mp4v" or "jpeg");
                    int w = Big16(spec[24..]), h = Big16(spec[26..]);
                    Dimensions(w, h);
                    if (width == 0) (width, height) = (w, h);
                }
                else
                {
                    Require(spec.Length >= 28 && codec.Type is "mp4a" or "alac" or "Opus" or "ac-3" or "ec-3");
                    channels = Big16(spec[16..]);
                    Require(channels is >= 1 and <= 8);
                }
                Samples(table, media);
            }

            if (extension == ".m4a")
            {
                Require(width == 0 && channels != 0);
                return new(MediaKind.Audio, "audio/mp4", Duration: duration, Channels: channels);
            }
            Require(width > 0);
            return new(MediaKind.Video, extension == ".mov" ? "video/quicktime" : "video/mp4",
                width, height, duration, channels == 0 ? null : channels);
        }

        private void Samples(List<Box> table, Box media)
        {
            var sizes = Body(One(table, "stsz"));
            Require(sizes.Length >= 12);
            int common = Big32(sizes[4..]), count = Big32(sizes[8..]);
            Require(count > 0 && count <= 1_000_000 - samples &&
                sizes.Length == 12 + (common == 0 ? 4 * count : 0));
            samples += count;
            var offsets = table.Single(b => b.Type is "stco" or "co64");
            int step = offsets.Type == "stco" ? 4 : 8;
            var chunks = Body(offsets);
            var grouping = Body(One(table, "stsc"));
            Require(chunks.Length >= 8 && grouping.Length >= 20);
            int total = Big32(chunks[4..]), rows = Big32(grouping[4..]);
            Require(total >= 1 && total <= count && chunks.Length == 8 + total * step &&
                rows >= 1 && rows <= total && grouping.Length == 8 + 12 * rows && Big32(grouping[8..]) == 1);

            int sample = 0, row = 0, next = 1, perChunk = 0, last = media.Start;
            for (int i = 1; i <= total; i++)
            {
                if ((i & 255) == 1) token.ThrowIfCancellationRequested();
                if (i == next)
                {
                    var entry = grouping[(8 + row++ * 12)..];
                    perChunk = Big32(entry[4..]);
                    Require(perChunk > 0 && Big32(entry[8..]) == 1);
                    next = row == rows ? total + 1 : Big32(entry[12..]);
                    Require(next > i && next <= (row == rows ? total + 1 : total));
                }
                var offset = chunks[(8 + (i - 1) * step)..];
                int position = step == 4 ? Big32(offset) : checked((int)BinaryPrimitives.ReadUInt64BigEndian(offset));
                Require(position >= last && position < media.End && perChunk <= count - sample);
                for (int j = 0; j < perChunk; j++)
                {
                    if ((sample & 4095) == 0) token.ThrowIfCancellationRequested();
                    int size = common == 0 ? Big32(sizes[(12 + 4 * sample)..]) : common;
                    Require(size > 0 && size <= media.End - position);
                    position += size;
                    sample++;
                }
                last = position;
            }
            Require(sample == count && row == rows);
        }

        private static double Duration(ReadOnlySpan<byte> header)
        {
            Require(header.Length >= 20 && header[0] <= 1);
            bool wide = header[0] == 1;
            Require(!wide || header.Length >= 32);
            int scale = Big32(header[(wide ? 20 : 12)..]);
            ulong ticks = wide ? BinaryPrimitives.ReadUInt64BigEndian(header[24..]) :
                BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
            double seconds = ticks / (double)scale;
            Require(scale > 0 && seconds is > 0 and <= MaxSeconds);
            return seconds;
        }

        private static Box One(List<Box> boxes, string type) => boxes.Single(b => b.Type == type);
        private ReadOnlySpan<byte> Body(Box box) => bytes.AsSpan(box.Start, box.End - box.Start);

        private List<Box> Children(Box parent, int skip = 0)
        {
            var result = new List<Box>();
            int position = parent.Start + skip;
            while (position < parent.End)
            {
                token.ThrowIfCancellationRequested();
                int remaining = parent.End - position;
                Require(++boxes <= MaxParts && remaining >= 8);
                var raw = bytes.AsSpan(position, remaining);
                int length = Big32(raw), header = 8;
                string type = Encoding.ASCII.GetString(raw.Slice(4, 4));
                if (length == 1)
                {
                    header = 16;
                    Require(remaining >= header);
                    length = checked((int)BinaryPrimitives.ReadUInt64BigEndian(raw[8..]));
                }
                else if (length == 0 && type == "mdat") length = remaining;
                Require(length >= header && length <= remaining);
                result.Add(new(type, position + header, position + length));
                position += length;
            }
            return result;
        }
    }
}
