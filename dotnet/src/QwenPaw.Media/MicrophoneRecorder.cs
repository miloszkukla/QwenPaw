using System.Buffers.Binary;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media;

/// <summary>Owner-initiated default microphone recording to an in-memory mono PCM WAV.</summary>
public sealed class MicrophoneRecorder : IMicrophoneRecording
{
    private const int HeaderSize = 44;
    private const int TicksPerSample = (int)(TimeSpan.TicksPerSecond / SampleRate);
    public const int MaximumSeconds = 120;
    public const int MaximumBytes = HeaderSize + SampleRate * sizeof(short) * MaximumSeconds;

    private const int StopRequested = 1;
    private const int CancelRequested = 2;
    private int _signal;
    private int _frames;

    public Task<byte[]> Completion { get; }
    public TimeSpan Duration => TimeSpan.FromTicks((long)Volatile.Read(ref _frames) * TicksPerSample);

    private MicrophoneRecorder(Func<IMicrophoneDevice> factory, TaskCompletionSource ready,
        TimeProvider clock, TimeSpan duration, int capacity, CancellationToken token) =>
        Completion = Task.Run(() => CaptureAsync(factory, ready, clock, duration, capacity, token));

    /// <summary>Call once from a fresh local record action. The token controls the entire recording.</summary>
    public static Task<MicrophoneRecorder> StartAsync(CancellationToken cancellationToken = default,
        TimeSpan? maxDuration = null, int maxBytes = MaximumBytes) =>
        StartCoreAsync(SystemDevice, cancellationToken, maxDuration, maxBytes);

    private static IMicrophoneDevice SystemDevice()
    {
        if (OperatingSystem.IsWindows()) return new MicrophoneWindows();
        if (OperatingSystem.IsLinux()) return new MicrophoneLinux();
        if (OperatingSystem.IsMacOS()) return new MicrophoneMac();
        throw new MediaException("Microphone recording is unavailable on this platform.");
    }

    internal static async Task<MicrophoneRecorder> StartCoreAsync(Func<IMicrophoneDevice> factory,
        CancellationToken cancellationToken = default, TimeSpan? maxDuration = null, int maxBytes = MaximumBytes,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var duration = maxDuration ?? TimeSpan.FromMinutes(1);
        if (duration.Ticks < TicksPerSample || duration > TimeSpan.FromSeconds(MaximumSeconds))
            throw new ArgumentOutOfRangeException(nameof(maxDuration), "Choose a positive duration up to two minutes.");
        if (maxBytes is < HeaderSize + sizeof(short) or > MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), $"Choose 46 to {MaximumBytes} bytes including the WAV header.");
        cancellationToken.ThrowIfCancellationRequested();

        int capacity = Math.Min((int)(duration.Ticks / TicksPerSample), (maxBytes - HeaderSize) / sizeof(short));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new MicrophoneRecorder(factory, ready, clock ?? TimeProvider.System, duration, capacity, cancellationToken);
        await Task.WhenAny(ready.Task, recorder.Completion).ConfigureAwait(false);
        if (!ready.Task.IsCompletedSuccessfully) await recorder.Completion.ConfigureAwait(false);
        return recorder;
    }

    /// <summary>Keep the captured samples. All callers observe the same result after the device closes.</summary>
    public Task<byte[]> StopAsync()
    {
        Interlocked.CompareExchange(ref _signal, StopRequested, 0);
        return Completion;
    }

    /// <summary>Discard an in-progress recording. Await Completion or DisposeAsync to wait for device release.</summary>
    public void Cancel() => Interlocked.Exchange(ref _signal, CancelRequested);

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try { await Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (MediaException) { } // Explicit stop and Completion report capture errors.
    }

    private void CheckCancelled(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _signal) == CancelRequested) throw new OperationCanceledException();
    }

    private async Task<byte[]> CaptureAsync(Func<IMicrophoneDevice> factory, TaskCompletionSource ready,
        TimeProvider clock, TimeSpan duration, int capacity, CancellationToken token)
    {
        var samples = new short[FramesPerBlock];
        var pcm = new byte[HeaderSize + capacity * sizeof(short)];
        try
        {
            int count = 0;
            CheckCancelled(token);
            using (var device = factory())
            {
                CheckCancelled(token);
                device.Start(token);
                CheckCancelled(token);
                long started = clock.GetTimestamp(), last = started;
                ready.SetResult();
                while (count < capacity && Volatile.Read(ref _signal) == 0)
                {
                    CheckCancelled(token);
                    long now = clock.GetTimestamp();
                    if (clock.GetElapsedTime(started, now) >= duration) break;
                    if (clock.GetElapsedTime(last, now) >= TimeSpan.FromSeconds(5))
                        throw new MediaException("The microphone stopped delivering audio. Check the input device and microphone access.");

                    int received = device.Read(samples);
                    CheckCancelled(token);
                    if ((uint)received > samples.Length)
                        throw new MediaException("The microphone returned an invalid audio block.");
                    if (received == 0)
                    {
                        await Task.Delay(8, token).ConfigureAwait(false);
                        continue;
                    }
                    last = clock.GetTimestamp();
                    int take = Math.Min(received, capacity - count);
                    for (int i = 0; i < take; i++)
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(HeaderSize + sizeof(short) * (count + i)), samples[i]);
                    count += take;
                    Volatile.Write(ref _frames, count);
                }
            }

            CheckCancelled(token);
            if (count == 0) throw new MediaException("No microphone samples were captured. Check the input and try a longer recording.");
            int length = HeaderSize + count * sizeof(short);
            WriteHeader(pcm.AsSpan(0, length));
            return pcm.AsSpan(0, length).ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CheckCancelled(token);
            if (error is MediaException) throw;
            throw error switch
            {
                DllNotFoundException or EntryPointNotFoundException or BadImageFormatException =>
                    new MediaException(OperatingSystem.IsLinux() ? "Microphone recording requires the system ALSA library (libasound.so.2)." :
                        "The system microphone library is unavailable."),
                UnauthorizedAccessException => new MediaException("Allow microphone access for this app in system settings."),
                _ => new MediaException("Microphone recording failed. Check the default input and microphone access.")
            };
        }
        finally
        {
            Array.Clear(samples);
            Array.Clear(pcm);
        }
    }

    private static void WriteHeader(Span<byte> wav)
    {
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav[4..], wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav[22..], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(wav[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav[28..], SampleRate * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(wav[32..], sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(wav[34..], 16);
        "data"u8.CopyTo(wav[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[40..], wav.Length - HeaderSize);
    }
}
