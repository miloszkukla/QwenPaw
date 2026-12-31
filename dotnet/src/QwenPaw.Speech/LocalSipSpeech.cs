using System.Runtime.CompilerServices;
using System.Threading.Channels;
using QwenPaw.Core;
using QwenPaw.Media;
using QwenPaw.Telephony;

namespace QwenPaw.Speech;

/// <summary>Local 8 kHz SIP speech. Each recognition stream owns its capture and segmentation state.</summary>
public sealed class LocalSipSpeech : ISipSpeech
{
    private readonly SipSpeechOptions _options;
    private readonly TranscriptionClient _whisper;
    private readonly SemaphoreSlim _recognition = new(1, 1);
    private readonly SemaphoreSlim _synthesis = new(2, 2);

    public LocalSipSpeech(SipSpeechOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _whisper = _options.CreateRecognizer();
    }

    public async IAsyncEnumerable<string> RecognizeAsync(SipCall call, IAsyncEnumerable<ReadOnlyMemory<short>> audio,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(audio);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queue = Channel.CreateBounded<ReadOnlyMemory<short>>(new BoundedChannelOptions(4)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
        var capture = new SpeechSegments(_options).CaptureAsync(audio, queue.Writer, lifetime.Token);
        try
        {
            await foreach (var samples in queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (samples.IsEmpty)
                {
                    yield return "";
                    continue;
                }
                var text = await RecognizeSegmentAsync(samples, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (text.Length != 0)
                    yield return text;
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            // A custom gateway may ignore the cancellation token while waiting for its next packet.
            // Capture owns no process and checks the cancelled token before forwarding further audio.
            await capture.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<string> RecognizeSegmentAsync(ReadOnlyMemory<short> samples, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.Whisper.TimeoutSeconds));
        try
        {
            await _recognition.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                byte[] wav = PhoneAudio.WhisperWave(samples.Span);
                var input = new Attachment("speech.wav", "audio/wav", Convert.ToBase64String(wav));
                string text = await _whisper.TranscribeAsync(input, deadline.Token).ConfigureAwait(false);
                if (text.Length > 65536)
                    throw new SpeechException("The local speech transcript exceeded the SIP limit.");
                return text.Equals("[BLANK_AUDIO]", StringComparison.OrdinalIgnoreCase) ||
                    text.Equals("[silence]", StringComparison.OrdinalIgnoreCase) ? "" : text;
            }
            finally
            {
                _recognition.Release();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Local speech recognition timed out.");
        }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<short>> SynthesizeAsync(SipCall call, string text,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(call);
        var clean = NativeVoice.Clean(text);
        short[] pcm;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            try
            {
                await _synthesis.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    pcm = await NativeVoice.SpeakAsync(_options, clean, deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    _synthesis.Release();
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Local speech synthesis timed out.");
            }
        }
        for (int offset = 0; offset < pcm.Length; offset += SpeechSegments.Frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return pcm.AsMemory(offset, Math.Min(SpeechSegments.Frame, pcm.Length - offset));
        }
    }
}
