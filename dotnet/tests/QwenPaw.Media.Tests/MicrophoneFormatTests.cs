using System.Runtime.InteropServices;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media.Tests;

// These checks exercise only managed structures and synthetic memory.
// No native audio entry point is called on any platform.
public sealed class MicrophoneFormatTests
{
    [Fact]
    public void WinMmUsesThePcmFormatAndPointerSizedWaveHeader()
    {
        var format = MicrophoneWindows.Format;
        Assert.Equal(18, Marshal.SizeOf<MicrophoneWindows.WaveFormat>());
        Assert.Equal(1, format.Format);
        Assert.Equal(1, format.Channels);
        Assert.Equal(16_000u, format.SampleRate);
        Assert.Equal(32_000u, format.ByteRate);
        Assert.Equal(16, format.BitsPerSample);
        Assert.Equal(2, format.BlockAlign);
        Assert.Equal(0, format.ExtraSize);
        Assert.Equal(IntPtr.Size == 8 ? 48 : 32, Marshal.SizeOf<MicrophoneWindows.WaveHeader>());
        Assert.Equal(IntPtr.Size + 4, (int)Marshal.OffsetOf<MicrophoneWindows.WaveHeader>("Recorded"));
        Assert.Equal(IntPtr.Size * 2 + 8, (int)Marshal.OffsetOf<MicrophoneWindows.WaveHeader>("Flags"));
    }

    [Fact]
    public void MacQueueUsesPackedSignedLinearPcmAndTheExpectedBufferPrefix()
    {
        var format = MicrophoneMac.Format;
        Assert.Equal(40, Marshal.SizeOf<MicrophoneMac.StreamDescription>());
        Assert.Equal(0x6C70636Du, format.FormatId);
        Assert.Equal(12u, format.Flags);
        Assert.Equal(16_000d, format.Rate);
        Assert.Equal(16u, format.Bits);
        Assert.Equal(1u, format.Channels);
        Assert.Equal(2u, format.BytesPerFrame);
        Assert.Equal(1u, format.FramesPerPacket);
        Assert.Equal(2u, format.BytesPerPacket);
        Assert.Equal(IntPtr.Size, (int)Marshal.OffsetOf<MicrophoneMac.BufferPrefix>("Data"));
        Assert.Equal(2 * IntPtr.Size, (int)Marshal.OffsetOf<MicrophoneMac.BufferPrefix>("Recorded"));
    }

    [Fact]
    public void NativeCopyAdmitsOnlyCompleteFramesWithinTheSuppliedBuffer()
    {
        var data = Marshal.AllocHGlobal(BlockBytes);
        try
        {
            short[] source = [short.MinValue, 0, short.MaxValue];
            Marshal.Copy(source, 0, data, source.Length);
            var samples = new short[3];
            Assert.Equal(3, CopySamples(data, 6, samples));
            Assert.Equal(source, samples);
            Assert.Equal(0, CopySamples(data, 0, samples));
            Assert.Throws<MediaException>(() => CopySamples(0, 2, samples));
            Assert.Throws<MediaException>(() => CopySamples(data, 3, samples));
            Assert.Throws<MediaException>(() => CopySamples(data, 8, samples));
            Assert.Throws<MediaException>(() => CopySamples(data, BlockBytes + 2, new short[FramesPerBlock + 1]));
            Assert.Throws<MediaException>(() => CopySamples(data, uint.MaxValue, samples));
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    [Theory]
    [InlineData(-11, 0)]
    [InlineData(-4, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(320, 320)]
    public void AlsaNonblockingResultsDistinguishIdleFromData(int nativeResult, int frames) =>
        Assert.Equal(frames, MicrophoneLinux.FrameCount(nativeResult));

    [Theory]
    [InlineData(-32)]
    [InlineData(-19)]
    [InlineData(-1)]
    [InlineData(321)]
    public void AlsaReadErrorsAndOversizedResultsAreNotSilentlyDropped(int result) =>
        Assert.Throws<MediaException>(() => MicrophoneLinux.FrameCount(result));
}
