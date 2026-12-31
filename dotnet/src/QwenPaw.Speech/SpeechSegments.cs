using System.Threading.Channels;

namespace QwenPaw.Speech;

internal sealed class SpeechSegments
{
    internal const int SampleRate = 8000, Frame = 160;
    private const int StartFrames = 3, MinimumFrames = 6, TailFrames = 10;
    private readonly int _silenceFrames, _maximum;
    private readonly long _minimumEnergy;
    private readonly short[] _frame = new short[Frame];
    private readonly short[] _history = new short[Frame * 8];
    private int _partial, _historyEnd, _historyCount;
    private short[]? _segment;
    private int _length, _voice, _quiet;

    internal SpeechSegments(SipSpeechOptions options)
    {
        _silenceFrames = options.SilenceMilliseconds / 20;
        _maximum = options.MaxUtteranceSeconds * SampleRate;
        _minimumEnergy = (long)options.Threshold * options.Threshold * Frame;
    }

    // An empty block is the bridge's playback interrupt. Only completed, sufficiently voiced blocks reach Whisper.
    internal async Task CaptureAsync(IAsyncEnumerable<ReadOnlyMemory<short>> audio,
        ChannelWriter<ReadOnlyMemory<short>> output, CancellationToken token)
    {
        try
        {
            await using var source = audio.GetAsyncEnumerator(token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool available;
                var next = source.MoveNextAsync();
                if (!next.IsCompleted && (_segment != null || _voice > 0 || _partial > 0))
                {
                    // A silence-suppressing gateway may stop sending packets altogether. Keep one read outstanding.
                    var read = next.AsTask();
                    try
                    {
                        var gap = TimeSpan.FromMilliseconds(Math.Max(1, _silenceFrames - _quiet) * 20);
                        available = await read.WaitAsync(gap, token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        if (!read.IsCompleted)
                            await FlushAsync(output, token).ConfigureAwait(false);
                        available = await read.ConfigureAwait(false);
                    }
                }
                else
                    available = await next.ConfigureAwait(false);
                if (!available)
                    break;
                var block = source.Current;
                while (block.Length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int take = Math.Min(block.Length, Frame - _partial);
                    block.Span[..take].CopyTo(_frame.AsSpan(_partial));
                    _partial += take;
                    block = block[take..];
                    if (_partial != Frame)
                        continue;
                    _partial = 0;
                    if (Accept() is { } result)
                        await output.WriteAsync(result, token).ConfigureAwait(false);
                }
            }
            await FlushAsync(output, token).ConfigureAwait(false);
            output.TryComplete();
        }
        catch (Exception ex)
        {
            output.TryComplete(ex);
        }
    }

    private async ValueTask FlushAsync(ChannelWriter<ReadOnlyMemory<short>> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_partial > 0)
        {
            _frame.AsSpan(_partial).Clear();
            _partial = 0;
            if (Accept() is { } last)
                await output.WriteAsync(last, token).ConfigureAwait(false);
        }
        if (Finish() is { } final)
            await output.WriteAsync(final, token).ConfigureAwait(false);
    }

    private ReadOnlyMemory<short>? Accept()
    {
        long energy = 0;
        foreach (short sample in _frame)
            energy += sample * sample;
        bool voiced = energy >= _minimumEnergy;
        if (_segment == null)
        {
            // Keep the 160 ms leading edge, including the three frames used to confirm speech.
            _frame.CopyTo(_history, _historyEnd);
            _historyEnd = (_historyEnd + Frame) % _history.Length;
            _historyCount = Math.Min(_history.Length, _historyCount + Frame);
            _voice = voiced ? _voice + 1 : 0;
            if (_voice < StartFrames)
                return null;
            _segment = new short[_maximum];
            int oldest = _historyCount == _history.Length ? _historyEnd : 0;
            _history.AsSpan(oldest, _historyCount - oldest).CopyTo(_segment);
            _history.AsSpan(0, oldest).CopyTo(_segment.AsSpan(_historyCount - oldest));
            _length = _historyCount;
            return ReadOnlyMemory<short>.Empty;
        }

        _frame.CopyTo(_segment, _length);
        _length += Frame;
        if (voiced)
            _voice++;
        _quiet = voiced ? 0 : _quiet + 1;
        return _length == _maximum || _quiet >= _silenceFrames ? Finish() : null;
    }

    private ReadOnlyMemory<short>? Finish()
    {
        ReadOnlyMemory<short>? result = null;
        if (_segment != null && _voice >= MinimumFrames)
            result = _segment.AsMemory(0, _length - Math.Max(0, _quiet - TailFrames) * Frame);
        _segment = null;
        _length = _voice = _quiet = _historyEnd = _historyCount = 0;
        return result;
    }
}
