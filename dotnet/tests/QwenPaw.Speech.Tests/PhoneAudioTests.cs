using System.Buffers.Binary;

namespace QwenPaw.Speech.Tests;

public sealed class PhoneAudioTests
{
    internal static byte[] Wave(short[] samples, int rate, bool streaming = false)
    {
        var bytes = new byte[44 + samples.Length * 2];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), streaming ? 0x7ffff024 : bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), streaming ? 0x7ffff000 : samples.Length * 2);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + 2 * i), samples[i]);
        return bytes;
    }

    private static short[] Tone(int rate, int frequency) =>
        Enumerable.Range(0, rate).Select(i => (short)(12000 * Math.Sin(2 * Math.PI * frequency * i / rate))).ToArray();

    [Fact]
    public void WhisperReceivesLinearInterpolationInASignedMono16KhzWave()
    {
        short[] original = [short.MinValue, 0, 100, -102, short.MaxValue];
        short[] doubled = [short.MinValue, -16384, 0, 50, 100, -1, -102, 16332, short.MaxValue, short.MaxValue];
        Assert.Equal(Wave(doubled, 16000), PhoneAudio.WhisperWave(original));
        Assert.Throws<SpeechException>(() => PhoneAudio.WhisperWave([]));
        Assert.Throws<SpeechException>(() => PhoneAudio.WhisperWave(new short[30 * 8000 + 1]));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(24000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void VoiceResamplingMaintainsToneAndDurationForEachOutputRate(int rate)
    {
        var expected = Tone(8000, 440);
        var actual = PhoneAudio.Wave(Wave(Tone(rate, 440), rate, true), default);
        Assert.Equal(8000, actual.Length);
        Assert.InRange(Enumerable.Range(30, 7900).Max(i => Math.Abs(actual[i] - expected[i])), 0, 200);
    }

    [Fact]
    public void FrequenciesAboveTelephoneBandwidthDoNotAliasIntoTheVoice()
    {
        short[] samples = PhoneAudio.Wave(Wave(Tone(22050, 6000), 22050), default);
        Assert.InRange(samples.Skip(50).Take(7900).Max(s => Math.Abs((int)s)), 0, 100);
    }

    [Fact]
    public void SupportsPaddedRiffMetadataAndLittleEndianSignedSamples()
    {
        short[] values = [short.MinValue, -1, 0, 1, short.MaxValue];
        byte[] source = Wave(values, 8000);
        byte[] wave = [.. source[..12], .. "JUNK"u8.ToArray(), 3, 0, 0, 0, 1, 2, 3, 0, .. source[12..]];
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        Assert.Equal(values, PhoneAudio.Wave(wave, default));
        Assert.Equal(values, PhoneAudio.Raw(source.AsSpan(44), default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(22)]
    [InlineData(24)]
    [InlineData(28)]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(36)]
    [InlineData(40)]
    public void MalformedWaveHeadersFailBeforePlayback(int offset)
    {
        var wave = Wave(Tone(22050, 220), 22050);
        wave[offset] ^= 0x7f;
        Assert.Throws<SpeechException>(() => PhoneAudio.Wave(wave, default));
    }

    [Fact]
    public void EmptyPartialAndOversizedPcmAreRejected()
    {
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[3], new byte[PhoneAudio.RawLimit + 2] })
            Assert.Throws<SpeechException>(() => PhoneAudio.Raw(bytes, default));
        foreach (var wave in new[]
        {
            Wave([], 8000), Wave([1], 48000), Wave([1, 2], 7999), Wave([1, 2], 48001),
            Wave(new short[90 * 8000 + 1], 8000), Wave([1, 2], 8000, streaming: true)[..^1],
            new byte[PhoneAudio.WaveLimit + 1]
        })
            Assert.Throws<SpeechException>(() => PhoneAudio.Wave(wave, default));
    }

    [Fact]
    public void CancellationIsCheckedBeforeProcessingNativePcm()
    {
        Assert.Throws<OperationCanceledException>(() => PhoneAudio.Raw([0, 1], new(true)));
        Assert.Throws<OperationCanceledException>(() => PhoneAudio.Wave(Wave([4, 5], 8000), new(true)));
    }
}
