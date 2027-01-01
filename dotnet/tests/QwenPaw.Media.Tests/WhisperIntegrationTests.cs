using QwenPaw.Core;

namespace QwenPaw.Media.Tests;

public sealed class WhisperIntegrationTests
{
    private sealed class WhisperFactAttribute : FactAttribute
    {
        public WhisperFactAttribute(bool ffmpeg = false)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QWENPAW_TEST_WHISPER_ASSETS")))
                Skip = "Set QWENPAW_TEST_WHISPER_ASSETS to run the optional speech fixture.";
            else if (ffmpeg && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QWENPAW_TEST_FFMPEG")))
                Skip = "Set QWENPAW_TEST_FFMPEG to the FFmpeg binary to run the WebM check.";
        }
    }

    private static string Root => Environment.GetEnvironmentVariable("QWENPAW_TEST_WHISPER_ASSETS")!;

    private static TranscriptionClient Client(string? ffmpeg = null)
    {
        string executable = OperatingSystem.IsWindows() ? "whisper-cli.exe" : "whisper-cli";
        return new TranscriptionClient(new WhisperOptions(Path.Combine(Root, "build", "bin", executable),
            Path.Combine(Root, "ggml-tiny.en.bin"), "en", ffmpeg));
    }

    [WhisperFact]
    public async Task TranscribesSpeechWithLocalWhisper()
    {
        var result = await Client().TranscribeFileAsync(Path.Combine(Root, "speech.wav"));
        Assert.Contains("Monday", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blue book", result, StringComparison.OrdinalIgnoreCase);
    }

    [WhisperFact]
    public async Task TranscribesSynthesizedWavFromMemory()
    {
        var audio = await File.ReadAllBytesAsync(Path.Combine(Root, "speech.wav"));
        var result = await Client().TranscribeWavAsync(audio);
        Assert.Contains("Monday", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blue book", result, StringComparison.OrdinalIgnoreCase);
    }

    [WhisperFact(ffmpeg: true)]
    public async Task ConvertsWebmVoiceBeforeTranscribing()
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Root, "speech.webm"));
        var client = Client(Environment.GetEnvironmentVariable("QWENPAW_TEST_FFMPEG"));
        var result = await client.TranscribeAsync(new Attachment("recording.webm", "audio/webm;codecs=opus",
            Convert.ToBase64String(bytes)));
        Assert.Contains("Monday", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blue book", result, StringComparison.OrdinalIgnoreCase);
    }
}
