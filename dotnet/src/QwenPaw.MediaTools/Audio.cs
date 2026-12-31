using System.Buffers.Binary;

namespace QwenPaw.MediaTools;

internal static partial class MediaFormat
{
    private static MediaDetails Wave(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.Length >= 44 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WAVE"u8) &&
            Little32(data[4..]) == data.Length - 8);
        data = data[12..];
        int channels = 0, rate = 0, blockSize = 0, size = 0, parts = 0;
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            Require(++parts <= MaxParts);
            var chunk = RiffChunk(ref data, out string type);
            if (type == "fmt ")
            {
                Require(channels == 0 && chunk.Length is 16 or 18 or 40);
                int format = Little16(chunk);
                channels = Little16(chunk[2..]);
                rate = Little32(chunk[4..]);
                blockSize = Little16(chunk[12..]);
                int bits = Little16(chunk[14..]);
                if (format == 65534)
                {
                    Require(chunk.Length == 40 && Little16(chunk[16..]) == 22 &&
                        chunk[28..].SequenceEqual(new byte[] { 0, 0, 16, 0, 128, 0, 0, 170, 0, 56, 155, 113 }));
                    format = Little32(chunk[24..]);
                }
                Require(channels is >= 1 and <= 8 && rate is >= 8000 and <= 192000 &&
                    (format == 1 && bits is 8 or 16 or 24 or 32 || format == 3 && bits is 32 or 64) &&
                    blockSize == channels * (bits / 8) && Little32(chunk[8..]) == rate * blockSize);
            }
            else if (type == "data")
            {
                Require(size == 0 && blockSize > 0 && chunk.Length > 0 && chunk.Length % blockSize == 0);
                size = chunk.Length;
            }
            else Require(type is "fact" or "LIST" or "bext" or "JUNK" or "PAD " or "cue " or "iXML" or "smpl");
        }
        Require(size > 0);
        return Audio("audio/wav", channels, rate, size / (double)(rate * blockSize));
    }

    private static MediaDetails Mp3(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (data.StartsWith("ID3"u8))
        {
            Require(data.Length >= 10 && data[3] is >= 2 and <= 4 && (data[6] | data[7] | data[8] | data[9]) < 128);
            int length = data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9];
            int prefix = length + 10 + (data[3] == 4 && (data[5] & 16) != 0 ? 10 : 0);
            Require(prefix <= 1024 * 1024 && prefix < data.Length);
            data = data[prefix..];
        }
        if (data.Length >= 128 && data[^128..].StartsWith("TAG"u8)) data = data[..^128];

        ReadOnlySpan<int> high = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> low = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        ReadOnlySpan<int> sampleRates = [44100, 48000, 32000];
        int channels = 0, rate = 0, frames = 0;
        long samples = 0;
        while (!data.IsEmpty)
        {
            if ((frames & 127) == 0) token.ThrowIfCancellationRequested();
            Require(data.Length >= 4 && data[0] == 255 && (data[1] & 230) == 226 && ++frames <= 160_000);
            int version = data[1] >> 3 & 3, index = data[2] >> 4, frequency = data[2] >> 2 & 3;
            Require(version != 1 && index is > 0 and < 15 && frequency != 3);
            int hz = sampleRates[frequency] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
            int count = data[3] >> 6 == 3 ? 1 : 2;
            Require(rate == 0 || rate == hz && channels == count);
            (rate, channels) = (hz, count);
            int size = (version == 3 ? 144000 * high[index] : 72000 * low[index]) / hz + (data[2] >> 1 & 1);
            Require(size <= data.Length);
            data = data[size..];
            samples += version == 3 ? 1152 : 576;
        }
        Require(frames >= 2);
        return Audio("audio/mpeg", channels, rate, samples / (double)rate);
    }

    private static MediaDetails Flac(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.Length >= 50 && data.StartsWith("fLaC"u8) && (data[4] & 127) == 0 && Big24(data[5..]) == 34);
        int rate = Big24(data[18..]) >> 4, channels = 1 + (data[20] >> 1 & 7);
        long samples = (long)(data[21] & 15) << 32 | BinaryPrimitives.ReadUInt32BigEndian(data[22..]);
        Require(Big16(data[8..]) >= 16 && Big16(data[10..]) >= Big16(data[8..]));
        data = data[4..];
        int count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Require(++count <= MaxParts && data.Length >= 4 && (count == 1 || (data[0] & 127) is >= 1 and <= 6));
            bool last = (data[0] & 128) != 0;
            int size = Big24(data[1..]);
            Require(size <= data.Length - 4);
            data = data[(size + 4)..];
            if (last) break;
        }
        Require(data.Length >= 8 && data[0] == 255 && (data[1] & 254) == 248);
        return Audio("audio/flac", channels, rate, samples / (double)rate);
    }

    private static MediaDetails Ogg(ReadOnlySpan<byte> data, bool opusOnly, CancellationToken token)
    {
        int pages = 0, channels = 0, rate = 0, preSkip = 0;
        uint serial = 0;
        long last = 0;
        bool ended = false;
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            Require(!ended && pages < MaxParts && data.Length >= 27 && data.StartsWith("OggS"u8) && data[4] == 0);
            int header = 27 + data[26];
            Require(header <= data.Length && (data[5] & 248) == 0 && Little32(data[18..]) == pages);
            int length = header;
            foreach (byte value in data[27..header]) length += value;
            Require(length <= data.Length);
            uint crc = 0;
            for (int i = 0; i < length; i++)
            {
                int value = i is >= 22 and <= 25 ? 0 : data[i];
                crc = crc << 8 ^ OggCrc[(int)(crc >> 24) ^ value];
            }
            Require(BinaryPrimitives.ReadUInt32LittleEndian(data[22..]) == crc);
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
            var payload = data[header..length];
            if (pages++ == 0)
            {
                Require(data[5] == 2);
                serial = id;
                if (payload.StartsWith("OpusHead"u8))
                {
                    Require(payload.Length >= 19 && payload[8] == 1);
                    channels = payload[9];
                    rate = 48000;
                    preSkip = Little16(payload[10..]);
                }
                else
                {
                    Require(!opusOnly && payload.Length >= 30 && payload.StartsWith("\u0001vorbis"u8));
                    channels = payload[11];
                    rate = Little32(payload[12..]);
                }
            }
            else Require(id == serial && (data[5] & 2) == 0);
            long granule = BinaryPrimitives.ReadInt64LittleEndian(data[6..]);
            ended = (data[5] & 4) != 0;
            Require(granule >= last || !ended && granule == -1);
            if (granule > last) last = granule;
            data = data[length..];
        }
        Require(pages >= 2 && ended);
        return Audio("audio/ogg", channels, rate, (last - preSkip) / (double)rate);
    }
}
