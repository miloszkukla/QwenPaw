using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using QwenPaw.Channels;

namespace QwenPaw.Telephony.Tests;

internal sealed class SipFixture : IAsyncDisposable, IChannelHandler, ISipSpeech
{
    internal const string Caller = "sip:alice@example.org";
    internal const string Line = "sip:paw@example.org";
    private readonly Pipe _requests = new();
    private readonly Pipe _responses = new();
    private readonly CancellationTokenSource _stop =
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly string _token = Guid.NewGuid().ToString("N");
    internal readonly Channel<IncomingMessage> Received = Channel.CreateUnbounded<IncomingMessage>();
    internal readonly Channel<ReadOnlyMemory<short>> Audio = Channel.CreateUnbounded<ReadOnlyMemory<short>>();
    internal readonly Channel<string> Speech = Channel.CreateUnbounded<string>();
    internal readonly Media Rtp = new();
    internal SipChannel Adapter { get; }
    internal CancellationToken Token => _stop.Token;
    internal Task Run { get; }
    internal Func<IncomingMessage, CancellationToken, Task>? Callback { get; set; }
    internal int MediaOpened { get; private set; }
    internal bool LongAnswer { get; set; }

    internal SipFixture(bool voice = false, bool start = true)
    {
        _stop.CancelAfter(TimeSpan.FromSeconds(15));
        string variable = "SIP_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, _token);
        try { Adapter = new(new([Caller], [Line]), 0, voice ? this : null, variable); }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        Run = start ? new SipConnection(Adapter, this, 5061, _requests.Reader.AsStream(),
            _responses.Writer.AsStream(), p =>
            {
                Assert.Equal(19200, p);
                MediaOpened++;
                return Rtp;
            }).RunAsync(Token) : Task.CompletedTask;
    }

    internal string Request(string method, string body = "", string from = Caller, string to = Line,
        string tag = "", int sequence = 1, string id = "call-1", bool auth = true, string callerTag = "alice")
    {
        var type = method == "INVITE" ? "application/sdp" : "text/plain; charset=utf-8";
        var authHeader = auth ? $"Authorization: Bearer {_token}\r\n" : "";
        string toTag = tag == "" ? "" : ";tag=" + tag;
        return $"{method} {to} SIP/2.0\r\nVia: SIP/2.0/TCP 127.0.0.1:5000;branch=z9hG4bK{id}-{sequence}\r\n" +
            $"From: Alice <{from}>;tag={callerTag}\r\nTo: <{to}>{toTag}\r\nCall-ID: {id}\r\n" +
            $"CSeq: {sequence} {method}\r\n{authHeader}Content-Type: {type}\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
    }

    internal async Task SendAsync(string text) => await WriteAsync(Encoding.UTF8.GetBytes(text));
    internal async Task WriteAsync(byte[] bytes) => await _requests.Writer.WriteAsync(bytes, Token);

    internal async Task<SipPacket> ReadAsync()
    {
        var packet = await SipPacket.ReadAsync(_responses.Reader, Token);
        return Assert.IsType<SipPacket>(packet);
    }

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        await Received.Writer.WriteAsync(message, cancellationToken);
        if (Callback != null) await Callback(message, cancellationToken);
    }

    public async IAsyncEnumerable<string> RecognizeAsync(SipCall call,
        IAsyncEnumerable<ReadOnlyMemory<short>> audio, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var samples in audio.WithCancellation(cancellationToken))
        {
            await Audio.Writer.WriteAsync(samples, cancellationToken);
            yield return await Speech.Reader.ReadAsync(cancellationToken);
        }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<short>> SynthesizeAsync(SipCall call, string text,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new short[] { 32124, -32124, 0 };
        yield return new short[157];
        if (LongAnswer) await Task.Delay(Timeout.Infinite, cancellationToken);
        else yield return new short[] { 8 };
    }

    internal sealed class Media : ISipMedia
    {
        internal readonly Channel<byte[]> Input = Channel.CreateUnbounded<byte[]>();
        internal readonly Channel<byte[]> Output = Channel.CreateUnbounded<byte[]>();
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Port => 19300;
        public ValueTask<byte[]> ReceiveAsync(CancellationToken ct) => Input.Reader.ReadAsync(ct);
        public ValueTask SendAsync(byte[] frame, CancellationToken ct) => Output.Writer.WriteAsync(frame, ct);
        public void Dispose() => Closed.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Adapter.Dispose();
        await _requests.Writer.CompleteAsync();
        await _responses.Reader.CompleteAsync();
        await _responses.Writer.CompleteAsync();
        _stop.Dispose();
    }
}
