using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;

namespace QwenPaw.Telephony;

public sealed record SipCall(string CallId, string FromUri, string ToUri);

/// <summary>One stream per call. PCM samples are signed 16-bit, 8 kHz, mono, without file headers.</summary>
public interface ISipSpeech
{
    /// <summary>Yield final transcripts. An empty string interrupts playback without starting a turn.</summary>
    IAsyncEnumerable<string> RecognizeAsync(SipCall call, IAsyncEnumerable<ReadOnlyMemory<short>> audio,
        CancellationToken cancellationToken);

    /// <summary>Yield blocks of 1–8,000 samples. The bridge frames and paces playback.</summary>
    IAsyncEnumerable<ReadOnlyMemory<short>> SynthesizeAsync(SipCall call, string text,
        CancellationToken cancellationToken);
}

internal interface ISipMedia : IDisposable
{
    int Port { get; }
    ValueTask<byte[]> ReceiveAsync(CancellationToken ct);
    ValueTask SendAsync(byte[] frame, CancellationToken ct);
}

internal sealed class SipMedia : ISipMedia
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    internal SipMedia(int remotePort)
    {
        try
        {
            if (remotePort == Port) throw new InvalidDataException("Invalid RTP peer.");
            _udp.Connect(IPAddress.Loopback, remotePort);
        }
        catch
        {
            _udp.Dispose();
            throw;
        }
    }

    public async ValueTask<byte[]> ReceiveAsync(CancellationToken ct) => (await _udp.ReceiveAsync(ct)).Buffer;
    public async ValueTask SendAsync(byte[] frame, CancellationToken ct) => await _udp.SendAsync(frame, ct);
    public void Dispose() => _udp.Dispose();
}

internal sealed class SipAudio
{
    private readonly uint _source = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
    private uint _timestamp = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
    private ushort _sequence = (ushort)RandomNumberGenerator.GetInt32(65536);
    private uint? _remote;
    private ushort _last;

    internal static int? Offer(string sdp)
    {
        var lines = sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is < 3 or > 100 || lines[0] != "v=0" ||
            lines.Count(line => line.StartsWith("m=", StringComparison.Ordinal)) != 1 ||
            lines.Count(line => line.StartsWith("c=", StringComparison.Ordinal)) != 1 ||
            !lines.Contains("c=IN IP4 127.0.0.1") ||
            lines.Any(line => line is "a=inactive" or "a=recvonly" or "a=sendonly" ||
                line.StartsWith("a=ptime:", StringComparison.Ordinal) && line != "a=ptime:20" ||
                line.StartsWith("a=rtpmap:0 ", StringComparison.OrdinalIgnoreCase) &&
                    !line.Equals("a=rtpmap:0 PCMU/8000", StringComparison.OrdinalIgnoreCase)))
            return null;
        var media = lines.Single(line => line.StartsWith("m=", StringComparison.Ordinal)).Split(' ');
        if (media.Length < 4 || media[0] != "m=audio" || media[2] != "RTP/AVP" ||
            !media.Skip(3).Contains("0") || !int.TryParse(media[1], out int port) || port is < 1024 or > 65535)
            return null;
        return port;
    }

    internal static string Answer(int port) =>
        $"v=0\r\no=paw {RandomNumberGenerator.GetInt32(int.MaxValue)} 1 IN IP4 127.0.0.1\r\n" +
        $"s=QwenPaw\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio {port} RTP/AVP 0\r\n" +
        "a=rtpmap:0 PCMU/8000\r\na=ptime:20\r\na=sendrecv\r\n";

    internal static short Decode(byte value)
    {
        int bits = ~value & 255;
        int magnitude = (((bits & 15) << 3) + 132) << ((bits >> 4) & 7);
        return (short)((bits & 128) != 0 ? 132 - magnitude : magnitude - 132);
    }

    internal static byte Encode(short sample)
    {
        int magnitude = Math.Min(32635, Math.Abs((int)sample)) + 132;
        int exponent = BitOperations.Log2((uint)magnitude) - 7;
        int mantissa = (magnitude >> (exponent + 3)) & 15;
        return (byte)~((sample < 0 ? 128 : 0) | (exponent << 4) | mantissa);
    }

    internal short[]? Unpack(ReadOnlySpan<byte> packet)
    {
        // This profile negotiates a fixed 20 ms packet without extensions, CSRCs or padding.
        if (packet.Length != 172 || packet[0] != 128 || (packet[1] & 127) != 0) return null;
        uint source = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (_remote != null && (_remote != source || (short)(sequence - _last) <= 0)) return null;
        _remote = source;
        _last = sequence;
        var pcm = new short[160];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = Decode(packet[12 + i]);
        return pcm;
    }

    internal byte[] Pack(ReadOnlySpan<short> pcm, bool marker)
    {
        if (pcm.Length != 160) throw new ArgumentException("Expected 160 PCM samples.");
        byte[] frame = new byte[172];
        frame[0] = 128;
        frame[1] = marker ? (byte)128 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), _sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), _timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), _source);
        _timestamp += 160;
        for (int i = 0; i < pcm.Length; i++) frame[i + 12] = Encode(pcm[i]);
        return frame;
    }
}
