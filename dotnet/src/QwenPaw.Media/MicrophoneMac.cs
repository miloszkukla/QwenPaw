using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media;

internal sealed class MicrophoneMac : IMicrophoneDevice
{
    private const string Audio = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    // Keep callbacks independent of managed device lifetime. A late callback
    // sees a retired ID and cannot enqueue a pointer for another recording.
    private static readonly ConcurrentDictionary<nint, ConcurrentQueue<nint>> Receivers = new();
    private static readonly InputCallback Callback = Receive;
    private static long _lastId;
    private readonly ConcurrentQueue<nint> _ready = new();
    private nint _id, _handle;

    [StructLayout(LayoutKind.Sequential)]
    internal struct StreamDescription
    {
        public double Rate;
        public uint FormatId, Flags, BytesPerPacket, FramesPerPacket, BytesPerFrame, Channels, Bits, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BufferPrefix
    {
        public uint Capacity;
        public nint Data;
        public uint Recorded;
    }

    internal static StreamDescription Format => new()
    {
        Rate = SampleRate, FormatId = 0x6C70636D, Flags = 4 | 8, // 'lpcm', signed integer, packed
        BytesPerPacket = sizeof(short), FramesPerPacket = 1, BytesPerFrame = sizeof(short), Channels = 1, Bits = 16
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InputCallback(nint id, nint queue, nint buffer, nint time, uint packets, nint descriptions);

    private static void Receive(nint id, nint queue, nint buffer, nint time, uint packets, nint descriptions)
    {
        // At most BlockCount buffers can be outstanding. Only the reader can
        // return them to Audio Queue Services for reuse.
        if (Receivers.TryGetValue(id, out var sink)) sink.Enqueue(buffer);
    }

    private static bool HasUsageDescription()
    {
        const uint utf8 = 0x08000100;
        nint bundle = CFBundleGetMainBundle();
        if (bundle == 0) return false;
        nint key = CFStringCreateWithCString(0, "NSMicrophoneUsageDescription", utf8);
        if (key == 0) return false;
        try
        {
            nint value = CFBundleGetValueForInfoDictionaryKey(bundle, key);
            return value != 0 && CFGetTypeID(value) == CFStringGetTypeID() && CFStringGetLength(value) > 0;
        }
        finally { CFRelease(key); }
    }

    public void Start(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Access without a usage description can terminate a macOS application.
        if (!HasUsageDescription())
            throw new MediaException("Use a macOS app bundle with NSMicrophoneUsageDescription to record audio.");
        _id = (nint)Interlocked.Increment(ref _lastId);
        if (!Receivers.TryAdd(_id, _ready)) throw new MediaException("Cannot initialize the microphone input queue.");
        var format = Format;
        cancellationToken.ThrowIfCancellationRequested();
        Check(AudioQueueNewInput(ref format, Callback, _id, 0, 0, 0, out nint handle));
        _handle = handle;
        for (int i = 0; i < BlockCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(AudioQueueAllocateBuffer(handle, BlockBytes, out nint buffer));
            Check(AudioQueueEnqueueBuffer(handle, buffer, 0, 0));
        }
        cancellationToken.ThrowIfCancellationRequested();
        Check(AudioQueueStart(handle, 0));
    }

    public int Read(short[] samples)
    {
        if (!_ready.TryDequeue(out nint address)) return 0;
        if (address == 0) throw new MediaException("macOS returned an empty microphone buffer.");
        var header = Marshal.PtrToStructure<BufferPrefix>(address);
        if (header.Recorded > header.Capacity) throw new MediaException("macOS returned an invalid microphone buffer.");
        int frames = CopySamples(header.Data, header.Recorded, samples);
        Check(AudioQueueEnqueueBuffer(_handle, address, 0, 0));
        return frames;
    }

    private static void Check(int status)
    {
        if (status != 0)
            throw new MediaException("Cannot capture audio. Check the macOS input device and Privacy & Security microphone access.");
    }

    public void Dispose()
    {
        Receivers.TryRemove(_id, out _);
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0) return;
        try { AudioQueueStop(handle, 1); }
        finally
        {
            // The queue owns every allocated buffer, including partial setup.
            if (AudioQueueDispose(handle, 1) != 0)
                throw new MediaException("macOS could not close the microphone cleanly.");
        }
    }

    [DllImport(Audio)]
    private static extern int AudioQueueNewInput(ref StreamDescription format, InputCallback callback, nint id,
        nint runLoop, nint mode, uint flags, out nint handle);

    [DllImport(Audio)]
    private static extern int AudioQueueAllocateBuffer(nint handle, uint size, out nint buffer);

    [DllImport(Audio)]
    private static extern int AudioQueueEnqueueBuffer(nint handle, nint buffer, uint packets, nint descriptions);

    [DllImport(Audio)]
    private static extern int AudioQueueStart(nint handle, nint time);

    [DllImport(Audio)]
    private static extern int AudioQueueStop(nint handle, byte immediate);

    [DllImport(Audio)]
    private static extern int AudioQueueDispose(nint handle, byte immediate);

    [DllImport(Foundation)]
    private static extern nint CFBundleGetMainBundle();

    [DllImport(Foundation)]
    private static extern nint CFBundleGetValueForInfoDictionaryKey(nint bundle, nint key);

    [DllImport(Foundation)]
    private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        uint encoding);

    [DllImport(Foundation)]
    private static extern nint CFStringGetLength(nint value);

    [DllImport(Foundation)]
    private static extern nuint CFGetTypeID(nint value);

    [DllImport(Foundation)]
    private static extern nuint CFStringGetTypeID();

    [DllImport(Foundation)]
    private static extern void CFRelease(nint value);
}
