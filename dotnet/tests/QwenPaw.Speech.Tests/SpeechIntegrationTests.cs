using QwenPaw.Media;
using QwenPaw.Telephony;
using Xunit.Abstractions;

namespace QwenPaw.Speech.Tests;

public sealed class SpeechIntegrationTests(ITestOutputHelper output)
{
    private sealed class SpeechFactAttribute : FactAttribute
    {
        public SpeechFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QWENPAW_TEST_WHISPER_ASSETS")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QWENPAW_TEST_FFMPEG")))
                Skip = "Set QWENPAW_TEST_WHISPER_ASSETS and QWENPAW_TEST_FFMPEG for the local speech round trip.";
        }
    }

    [SpeechFact]
    public async Task OfflineFliteToTelephonePcmToWhisperProducesTheSpokenWords()
    {
        var assets = Environment.GetEnvironmentVariable("QWENPAW_TEST_WHISPER_ASSETS")!;
        var ffmpeg = Environment.GetEnvironmentVariable("QWENPAW_TEST_FFMPEG")!;
        var executable = OperatingSystem.IsWindows() ? "whisper-cli.exe" : "whisper-cli";
        var whisper = new WhisperOptions(Path.Combine(assets, "build", "bin", executable),
            Path.Combine(assets, "ggml-tiny.en.bin"), "en");
        ISipSpeech speech = new LocalSipSpeech(new(whisper, ffmpeg, SpeechBackend.FfmpegFlite));
        var call = new SipCall("fixture", "sip:caller@invalid", "sip:host@invalid");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        const string phrase = "Today is Monday. The meeting starts at nine in the morning. Please bring the blue book.";
        var audio = await speech.SynthesizeAsync(call, phrase, limit.Token).ToArrayAsync(limit.Token);
        Assert.InRange(audio.Sum(block => block.Length), 16000, 80000);
        Assert.All(audio, block => Assert.InRange(block.Length, 1, 160));
        Assert.All(audio.SkipLast(1), block => Assert.Equal(160, block.Length));
        var results = await speech.RecognizeAsync(call, audio.ToAsyncEnumerable(), limit.Token).ToArrayAsync(limit.Token);
        Assert.Equal("", results[0]);
        var transcript = string.Join(" ", results).Trim();
        output.WriteLine($"Recognized the synthetic recording as {transcript}");
        Assert.Contains("Monday", transcript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blue book", transcript, StringComparison.OrdinalIgnoreCase);
    }
}
