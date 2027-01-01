namespace QwenPaw.Media;

/// <summary>A single owner-requested recording. Stop to keep, cancel or dispose to discard.</summary>
public interface IMicrophoneRecording : IAsyncDisposable
{
    Task<byte[]> Completion { get; }
    Task<byte[]> StopAsync();
    void Cancel();
    TimeSpan Duration { get; }
}

// The recorder owns the device from construction through every Start failure.
// Read is nonblocking and reports a frame count, or zero when no block is ready.
// The recorder serializes calls. Platform callbacks must never enter the host.
internal interface IMicrophoneDevice : IDisposable
{
    const int SampleRate = 16_000;
    const int FramesPerBlock = 320;
    const int BlockBytes = FramesPerBlock * sizeof(short);
    const int BlockCount = 8;

    void Start(CancellationToken cancellationToken);
    int Read(short[] samples);

    static int CopySamples(nint data, uint bytes, short[] samples)
    {
        if (data == 0 || bytes > BlockBytes || (bytes & 1) != 0 || bytes / sizeof(short) > samples.Length)
            throw new MediaException("The microphone returned an invalid PCM block.");
        int frames = (int)bytes / sizeof(short);
        System.Runtime.InteropServices.Marshal.Copy(data, samples, 0, frames);
        return frames;
    }
}
