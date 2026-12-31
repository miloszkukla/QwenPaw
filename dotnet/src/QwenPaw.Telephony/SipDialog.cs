using System.Threading.Channels;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

internal sealed class SipDialog(SipChannel owner, IChannelHandler handler, SipPacket invite, string tag,
    ISipMedia media, CancellationToken connection)
{
    internal SipCall Call { get; } = new(invite.CallId, invite.From, invite.To);
    private readonly TaskCompletionSource _ack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _end = CancellationTokenSource.CreateLinkedTokenSource(connection);
    private readonly SemaphoreSlim _speaker = new(1, 1);
    private readonly SipAudio _codec = new();
    private readonly Channel<ReadOnlyMemory<short>> _audio = Channel.CreateBounded<ReadOnlyMemory<short>>(
        new BoundedChannelOptions(150) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Channel<(IncomingMessage Message, CancellationToken Turn)> _turns =
        Channel.CreateBounded<(IncomingMessage, CancellationToken)>(32);
    private CancellationTokenSource? _playback;
    private ChannelTarget? _target;

    internal bool Matches(SipPacket packet) => packet.From == Call.FromUri && packet.To == Call.ToUri &&
        packet.CallId == Call.CallId && packet.FromTag == invite.FromTag && packet.ToTag == tag;

    internal bool Acknowledge(SipPacket packet) =>
        Matches(packet) && packet.Sequence == invite.Sequence && (_ack.TrySetResult() || _ack.Task.IsCompleted);

    internal bool CanEnd(SipPacket packet) => Matches(packet) && packet.Sequence > invite.Sequence;

    internal void End()
    {
        try { _end.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task RunAsync(Func<CancellationToken, Task> retransmit)
    {
        var ct = _end.Token;
        Task[] workers = [];
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(32));
            int delay = 500;
            while (!_ack.Task.IsCompleted)
            {
                var timer = Task.Delay(delay, timeout.Token);
                if (await Task.WhenAny(_ack.Task, timer) == _ack.Task) break;
                await timer;
                await retransmit(timeout.Token);
                delay = Math.Min(4000, delay * 2);
            }
            timeout.Cancel();
            ct.ThrowIfCancellationRequested();
            workers = [ReadAudioAsync(ct), DispatchAsync(ct), RecognizeAsync(ct)];
            var finished = await Task.WhenAny(workers);
            await finished;
        }
        finally
        {
            await _end.CancelAsync();
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Interrupt();
            await _speaker.WaitAsync();
            _speaker.Release();
            media.Dispose();
            owner.Release(Call.CallId);
            _end.Dispose();
        }
    }

    private async Task ReadAudioAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var frame = await media.ReceiveAsync(ct);
            if (_codec.Unpack(frame) is { } pcm) _audio.Writer.TryWrite(pcm);
        }
    }

    private void Interrupt()
    {
        if (_target != null) owner.Revoke(_target);
        _playback?.Cancel();
        _playback?.Dispose();
        _target = null;
        _playback = null;
    }

    private async Task RecognizeAsync(CancellationToken ct)
    {
        var transcripts = owner.Speech!.RecognizeAsync(Call, _audio.Reader.ReadAllAsync(ct), ct);
        await foreach (var transcript in transcripts.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            Interrupt();
            if (string.IsNullOrWhiteSpace(transcript)) continue;
            if (transcript.Length > 65536) throw new InvalidDataException("SIP transcript too long.");
            _playback = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var turn = _playback.Token;
            _target = owner.Bind(Call.ToUri, (text, token) => SpeakAsync(text, turn, token));
            var message = new IncomingMessage("sip", Guid.NewGuid().ToString("N"), Call.FromUri,
                "sip:" + Call.CallId, _target, transcript.Trim(), false);
            if (!_turns.Writer.TryWrite((message, turn)))
                throw new IOException("SIP transcript queue full.");
        }
    }

    private async Task DispatchAsync(CancellationToken ct)
    {
        await foreach (var (message, turn) in _turns.Reader.ReadAllAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try { await handler.HandleAsync(message, ct); }
            catch (Exception ex) when (turn.IsCancellationRequested &&
                ex is OperationCanceledException or UnauthorizedAccessException)
            {
                // A new utterance invalidates playback only, not the host's call session.
            }
        }
    }

    private async Task<string> SpeakAsync(string text, CancellationToken turn, CancellationToken caller)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(turn, caller);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = lifetime.Token;
        await _speaker.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var frame = new short[160];
            int used = 0;
            bool first = true;
            async Task FlushAsync()
            {
                ct.ThrowIfCancellationRequested();
                await media.SendAsync(_codec.Pack(frame, first), ct);
                first = false;
                used = 0;
                await Task.Delay(20, ct);
            }

            var blocks = owner.Speech!.SynthesizeAsync(Call, text, ct);
            await foreach (var block in blocks.WithCancellation(ct))
            {
                if (block.Length is < 1 or > 8000) throw new InvalidDataException("Invalid SIP speech block.");
                for (int offset = 0; offset < block.Length;)
                {
                    int size = Math.Min(frame.Length - used, block.Length - offset);
                    block.Slice(offset, size).CopyTo(frame.AsMemory(used));
                    offset += size;
                    used += size;
                    if (used == frame.Length) await FlushAsync();
                }
            }
            if (used > 0)
            {
                Array.Clear(frame, used, frame.Length - used);
                await FlushAsync();
            }
            if (first) throw new IOException("SIP speech synthesis produced no audio.");
            return "sip:audio:" + Guid.NewGuid().ToString("N");
        }
        finally
        {
            _speaker.Release();
        }
    }
}
