using System.Runtime.InteropServices;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media;

// Use WinMM's polling mode. Each WAVEHDR and its PCM payload have a fixed
// address until the driver returns the buffer and the header is unprepared.
internal sealed class MicrophoneWindows : IMicrophoneDevice
{
    private const string Winmm = "winmm.dll";
    private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));
    private static readonly byte[] Silence = new byte[BlockBytes];
    private readonly nint[] _headers = new nint[BlockCount];
    private nint _handle;
    private int _prepared, _next;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort Format, Channels;
        public uint SampleRate, ByteRate;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveHeader
    {
        public nint Data;
        public uint Capacity, Recorded;
        public nuint User;
        public uint Flags, Loops;
        public nint Next;
        public nuint Reserved;
    }

    internal static WaveFormat Format => new()
    {
        Format = 1, Channels = 1, SampleRate = SampleRate, ByteRate = SampleRate * sizeof(short),
        BlockAlign = sizeof(short), BitsPerSample = 16
    };

    public void Start(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = Format;
        uint opened = waveInOpen(out nint handle, uint.MaxValue, ref format, 0, 0, 0);
        if (opened != 0) throw new MediaException(opened switch
        {
            4 => "The default microphone is busy. Close other recording apps and try again.",
            32 => "The default microphone cannot supply 16 kHz mono PCM.",
            _ => "Cannot open the default microphone. Check Windows input settings and microphone privacy permissions."
        });
        _handle = handle;
        for (int i = 0; i < _headers.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            nint address = _headers[i] = Marshal.AllocHGlobal(HeaderSize + BlockBytes);
            var header = new WaveHeader { Data = address + HeaderSize, Capacity = BlockBytes };
            Marshal.Copy(Silence, 0, header.Data, BlockBytes);
            Marshal.StructureToPtr(header, address, false);
            Check(waveInPrepareHeader(handle, address, HeaderSize));
            _prepared++;
            Check(waveInAddBuffer(handle, address, HeaderSize));
        }
        cancellationToken.ThrowIfCancellationRequested();
        Check(waveInStart(handle));
    }

    public int Read(short[] samples)
    {
        const int done = 1;
        nint address = _headers[_next];
        if ((Marshal.ReadInt32(address, FlagsOffset) & done) == 0) return 0;
        var header = Marshal.PtrToStructure<WaveHeader>(address);
        if (header.Data != address + HeaderSize || header.Recorded > header.Capacity)
            throw new MediaException("Windows returned an invalid microphone buffer.");
        int frames = CopySamples(header.Data, header.Recorded, samples);
        Check(waveInAddBuffer(_handle, address, HeaderSize));
        _next = (_next + 1) % _headers.Length;
        return frames;
    }

    private static void Check(uint code)
    {
        if (code != 0) throw new MediaException("Windows could not capture audio from the selected input device.");
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0) return;
        uint closed;
        try
        {
            // A reset returns all queued headers. Retry once if the driver
            // still owns one. Never free a block that may still be in use.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                waveInReset(handle);
                for (int i = 0; i < _headers.Length; i++)
                    if (_headers[i] != 0 && (i >= _prepared || waveInUnprepareHeader(handle, _headers[i], HeaderSize) == 0))
                        Release(i);
                if (Array.TrueForAll(_headers, p => p == 0)) break;
            }
        }
        finally
        {
            closed = waveInClose(handle);
            if (closed == 0)
                for (int i = 0; i < _headers.Length; i++)
                    if (_headers[i] != 0) Release(i);
        }
        if (closed != 0) throw new MediaException("Windows could not close the microphone cleanly.");
    }

    private void Release(int index)
    {
        var address = _headers[index];
        Marshal.Copy(Silence, 0, address + HeaderSize, BlockBytes);
        Marshal.FreeHGlobal(address);
        _headers[index] = 0;
    }

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInOpen(out nint handle, uint deviceId, ref WaveFormat format, nint callback, nint user, uint flags);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInPrepareHeader(nint handle, nint header, int size);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInAddBuffer(nint handle, nint header, int size);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInStart(nint handle);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInReset(nint handle);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInUnprepareHeader(nint handle, nint header, int size);

    [DllImport(Winmm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint waveInClose(nint handle);
}
