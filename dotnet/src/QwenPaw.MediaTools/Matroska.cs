using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.MediaTools;

internal static partial class MediaFormat
{
    private static MediaDetails Matroska(byte[] bytes, bool webm, CancellationToken token) =>
        new EbmlReader(bytes, token).Read(webm);

    private sealed class EbmlReader(byte[] bytes, CancellationToken token)
    {
        private readonly record struct Element(ulong Id, int Start, int End);
        private int parts;

        internal MediaDetails Read(bool webm)
        {
            var top = Children(new(0, 0, bytes.Length));
            Require(top.Count == 2 && top[0].Id == 0x1a45dfa3 && top[1].Id == 0x18538067);
            string docType = Text(One(Children(top[0]), 0x4282));
            Require(docType == (webm ? "webm" : "matroska"));
            var segment = Children(top[1]);
            Require(!segment.Any(e => e.Id == 0x1941a469));
            var info = Children(One(segment, 0x1549a966));
            var scaleElement = info.SingleOrDefault(e => e.Id == 0x2ad7b1);
            ulong scale = scaleElement.Id == 0 ? 1_000_000 : Number(scaleElement);
            var duration = Data(One(info, 0x4489));
            Require(duration.Length is 4 or 8);
            double ticks = duration.Length == 4 ? BinaryPrimitives.ReadSingleBigEndian(duration) :
                BinaryPrimitives.ReadDoubleBigEndian(duration);
            double seconds = ticks * scale / 1_000_000_000;
            Require(scale > 0 && seconds is > 0 and <= MaxSeconds);

            var all = new HashSet<ulong>();
            var videos = new HashSet<ulong>();
            int width = 0, height = 0;
            foreach (var track in Children(One(segment, 0x1654ae6b)).Where(e => e.Id == 0xae))
            {
                var fields = Children(track);
                ulong id = Number(One(fields, 0xd7));
                Require(id > 0 && all.Add(id) && all.Count <= 8 && !fields.Any(e => e.Id == 0x6d80));
                ulong type = Number(One(fields, 0x83));
                string codec = Text(One(fields, 0x86));
                if (type == 1)
                {
                    Require(codec is "V_VP8" or "V_VP9" or "V_AV1" ||
                        !webm && (codec is "V_MPEG4/ISO/AVC" or "V_MPEGH/ISO/HEVC"));
                    var video = Children(One(fields, 0xe0));
                    int w = checked((int)Number(One(video, 0xb0)));
                    int h = checked((int)Number(One(video, 0xba)));
                    Dimensions(w, h);
                    if (videos.Add(id) && width == 0) (width, height) = (w, h);
                }
                else
                {
                    Require(type == 2 && (codec is "A_OPUS" or "A_VORBIS" ||
                        !webm && (codec is "A_FLAC" or "A_AAC" or "A_MPEG/L3")));
                }
            }

            bool videoSample = false;
            foreach (var cluster in segment.Where(e => e.Id == 0x1f43b675))
            {
                var frames = Children(cluster);
                ulong start = Number(One(frames, 0xe7));
                Require(start <= ticks);
                foreach (var frame in frames.Where(e => e.Id is 0xa0 or 0xa3))
                {
                    var block = frame.Id == 0xa0 ? One(Children(frame), 0xa1) : frame;
                    int position = block.Start;
                    ulong track = ReadVint(ref position, block.End, false);
                    Require(all.Contains(track) && block.End - position >= 4);
                    if (videos.Contains(track)) videoSample = true;
                }
            }
            Require(videoSample);
            return new(MediaKind.Video, webm ? "video/webm" : "video/x-matroska", width, height, seconds);
        }

        private static Element One(List<Element> elements, ulong id) => elements.Single(e => e.Id == id);
        private ReadOnlySpan<byte> Data(Element element) => bytes.AsSpan(element.Start, element.End - element.Start);

        private string Text(Element element)
        {
            var data = Data(element);
            Require(data.Length is > 0 and <= 64);
            return Encoding.ASCII.GetString(data);
        }

        private ulong Number(Element element)
        {
            var data = Data(element);
            Require(data.Length is > 0 and <= 8);
            ulong value = 0;
            foreach (byte b in data) value = value << 8 | b;
            return value;
        }

        private List<Element> Children(Element element)
        {
            var result = new List<Element>();
            int position = element.Start;
            while (position < element.End)
            {
                if ((parts & 255) == 0) token.ThrowIfCancellationRequested();
                Require(++parts <= 100_000);
                ulong id = ReadVint(ref position, element.End, true);
                ulong size = ReadVint(ref position, element.End, false);
                if (size == ulong.MaxValue && id == 0x18538067) size = (ulong)(element.End - position);
                Require(size <= (ulong)(element.End - position));
                int end = position + (int)size;
                result.Add(new(id, position, end));
                position = end;
            }
            return result;
        }

        private ulong ReadVint(ref int position, int end, bool identifier)
        {
            Require(position < end && bytes[position] != 0);
            byte first = bytes[position++];
            int marker = 128, length = 1;
            while ((first & marker) == 0)
            {
                length++;
                marker >>= 1;
            }
            Require(length <= (identifier ? 4 : 8) && length - 1 <= end - position);
            ulong value = identifier ? first : (ulong)(first & (marker - 1));
            for (int i = 1; i < length; i++) value = value << 8 | bytes[position++];
            return !identifier && value == (1UL << (7 * length)) - 1 ? ulong.MaxValue : value;
        }
    }
}
