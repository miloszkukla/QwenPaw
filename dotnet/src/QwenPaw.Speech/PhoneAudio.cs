using System.Buffers.Binary;

namespace QwenPaw.Speech;

internal static class PhoneAudio
{
    internal const int MaximumSeconds = 90;
    private const int Rate = SpeechSegments.SampleRate;
    private const int HeaderLimit = 65536;
    internal const int WaveLimit = HeaderLimit + 48000 * 2 * MaximumSeconds;
    internal const int RawLimit = Rate * 2 * MaximumSeconds;

    internal static byte[] WhisperWave(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length is 0 or > 30 * Rate)
            throw new SpeechException("Invalid local utterance duration.");
        var data = new byte[44 + pcm.Length * 4];
        "RIFF"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length - 8);
        "WAVEfmt "u8.CopyTo(data.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(34), 16);
        "data"u8.CopyTo(data.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(40), data.Length - 44);
        for (int i = 0; i < pcm.Length; i++)
        {
            short next = pcm[Math.Min(i + 1, pcm.Length - 1)];
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(44 + 4 * i), pcm[i]);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(46 + 4 * i), (short)((pcm[i] + next) / 2));
        }
        return data;
    }

    private static SpeechException Invalid() => new("The selected speech tool returned invalid or excessive PCM audio.");

    internal static short[] Raw(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (data.Length is 0 or > RawLimit || data.Length % 2 != 0)
            throw Invalid();
        var result = new short[data.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            result[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(2 * i)..]);
        }
        return result;
    }

    internal static short[] Wave(ReadOnlySpan<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is < 44 or > WaveLimit || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WAVE"u8))
            throw Invalid();
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        // eSpeak NG writes sentinel sizes for non-seekable stdout. The bounded pipe and EOF define the data size.
        bool streaming = length >= 0x7fff0000;
        if (!streaming && length != data.Length - 8)
            throw Invalid();
        int rate = 0;
        for (int offset = 12; offset + 8 <= Math.Min(data.Length, HeaderLimit);)
        {
            var id = data.Slice(offset, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            offset += 8;
            var bytes = data[offset..];
            if (id.SequenceEqual("data"u8))
            {
                if (rate == 0 || size != bytes.Length && (!streaming || size < 0x7fff0000) ||
                    bytes.Length == 0 || bytes.Length % 2 != 0 || bytes.Length > MaximumSeconds * rate * 2)
                    throw Invalid();
                return rate == Rate ? Raw(bytes, token) : Downsample(bytes, rate, token);
            }
            if (size > bytes.Length || size > HeaderLimit)
                throw Invalid();
            if (id.SequenceEqual("fmt "u8))
            {
                if (rate != 0 || size < 16 || BinaryPrimitives.ReadInt16LittleEndian(bytes) != 1 ||
                    BinaryPrimitives.ReadInt16LittleEndian(bytes[2..]) != 1 ||
                    BinaryPrimitives.ReadInt16LittleEndian(bytes[12..]) != 2 ||
                    BinaryPrimitives.ReadInt16LittleEndian(bytes[14..]) != 16)
                    throw Invalid();
                rate = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                if (rate is < Rate or > 48000 || BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) != 2 * rate)
                    throw Invalid();
            }
            offset += (int)size + (int)(size & 1);
        }
        throw Invalid();
    }

    // Windowed-sinc low-pass filtering prevents speech above telephone bandwidth from folding into the call.
    private static short[] Downsample(ReadOnlySpan<byte> bytes, int rate, CancellationToken token)
    {
        const int radius = 16, taps = 2 * radius, phases = 256;
        int source = bytes.Length / 2;
        int count = (int)((long)source * Rate / rate);
        if (count < 1)
            throw Invalid();
        double cutoff = 3600d / rate;
        var kernel = new double[phases * taps];
        for (int phase = 0; phase < phases; phase++)
        {
            double total = 0;
            for (int i = 0; i < taps; i++)
            {
                double x = i - radius + 1 - (double)phase / phases;
                double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
                double weight = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * x / radius));
                kernel[phase * taps + i] = weight;
                total += weight;
            }
            for (int i = 0; i < taps; i++)
                kernel[phase * taps + i] /= total;
        }
        var result = new short[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            long time = (long)i * rate;
            int first = (int)(time / Rate) - radius + 1;
            int phase = (int)(time % Rate) * phases / Rate;
            double sum = 0;
            for (int j = Math.Max(0, -first); j < Math.Min(taps, source - first); j++)
                sum += kernel[phase * taps + j] * BinaryPrimitives.ReadInt16LittleEndian(bytes[(2 * (first + j))..]);
            result[i] = (short)Math.Clamp(Math.Round(sum), short.MinValue, short.MaxValue);
        }
        return result;
    }
}
