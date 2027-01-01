using System.Runtime.InteropServices;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media;

internal sealed class MicrophoneLinux : IMicrophoneDevice
{
    private const string Alsa = "libasound.so.2";
    private nint _handle;

    public void Start(CancellationToken cancellationToken)
    {
        const int capture = 1, nonBlocking = 1;
        const int interleaved = 3, signed16Little = 2, signed16Big = 3;
        cancellationToken.ThrowIfCancellationRequested();
        int opened = snd_pcm_open(out nint handle, "default", capture, nonBlocking);
        if (opened < 0) throw new MediaException(opened switch
        {
            -13 or -1 => "Allow this app to use the default ALSA input device.",
            -16 => "The default ALSA microphone is busy. Close other recording apps and try again.",
            _ => "Cannot open the default ALSA microphone. Check your audio settings and input device."
        });
        _handle = handle;
        cancellationToken.ThrowIfCancellationRequested();
        int format = BitConverter.IsLittleEndian ? signed16Little : signed16Big;
        if (snd_pcm_set_params(handle, format, interleaved, 1, SampleRate, 1, 80_000) < 0)
            throw new MediaException("The default ALSA input cannot supply 16 kHz mono PCM.");
        cancellationToken.ThrowIfCancellationRequested();
        if (snd_pcm_start(handle) < 0)
            throw new MediaException("Cannot start the default ALSA microphone.");
    }

    public int Read(short[] samples) =>
        FrameCount(snd_pcm_readi(_handle, samples, (nuint)samples.Length));

    internal static int FrameCount(nint result) => result switch
    {
        -11 or -4 => 0, // EAGAIN or EINTR
        -32 => throw new MediaException("The ALSA microphone overran its input buffer. Try recording again."),
        < 0 or > FramesPerBlock => throw new MediaException("Lost audio from the default ALSA input device."),
        _ => (int)result
    };

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0) return;
        try { snd_pcm_drop(handle); }
        finally
        {
            if (snd_pcm_close(handle) < 0)
                throw new MediaException("Could not close the ALSA input device cleanly.");
        }
    }

    [DllImport(Alsa)]
    private static extern int snd_pcm_open(out nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int stream, int mode);

    [DllImport(Alsa)]
    private static extern int snd_pcm_set_params(nint handle, int format, int access, uint channels,
        uint rate, int softResample, uint latency);

    [DllImport(Alsa)]
    private static extern int snd_pcm_start(nint handle);

    [DllImport(Alsa)]
    private static extern nint snd_pcm_readi(nint handle, [Out] short[] samples, nuint frames);

    [DllImport(Alsa)]
    private static extern int snd_pcm_drop(nint handle);

    [DllImport(Alsa)]
    private static extern int snd_pcm_close(nint handle);
}
