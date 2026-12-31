using System.Runtime.CompilerServices;
using QwenPaw.Media;

[assembly: InternalsVisibleTo("QwenPaw.Speech.Tests")]

namespace QwenPaw.Speech;

public enum SpeechBackend { EspeakNg, FfmpegFlite }

/// <summary>Explicit local tools and thresholds for a single SIP speech adapter.</summary>
public sealed record SipSpeechOptions(WhisperOptions Whisper, string Executable,
    SpeechBackend Backend = SpeechBackend.EspeakNg, string? Voice = null, int Threshold = 500,
    int SilenceMilliseconds = 600, int MaxUtteranceSeconds = 20, int TimeoutSeconds = 30)
{
    internal string SelectedVoice => Voice ?? (Backend == SpeechBackend.EspeakNg ? "en" : "slt");

    public SipSpeechOptions Validate()
    {
        _ = CreateRecognizer();
        return this;
    }

    internal TranscriptionClient CreateRecognizer()
    {
        ArgumentNullException.ThrowIfNull(Whisper);
        if (!Enum.IsDefined(Backend))
            throw new ArgumentOutOfRangeException(nameof(Backend));
        if (Threshold is < 1 or > 32767)
            throw new ArgumentOutOfRangeException(nameof(Threshold));
        if (MaxUtteranceSeconds is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(MaxUtteranceSeconds));
        if (SilenceMilliseconds is < 100 or > 2000 || SilenceMilliseconds % 20 != 0 ||
            SilenceMilliseconds >= 1000 * MaxUtteranceSeconds)
            throw new ArgumentOutOfRangeException(nameof(SilenceMilliseconds));
        if (TimeoutSeconds is < 1 or > 120)
            throw new ArgumentOutOfRangeException(nameof(TimeoutSeconds));
        string voice = SelectedVoice;
        if (voice.Length is < 1 or > 48 || !char.IsAsciiLetterOrDigit(voice[0]) ||
            voice.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '+')) ||
            Backend == SpeechBackend.FfmpegFlite && voice is not ("awb" or "kal" or "kal16" or "rms" or "slt"))
            throw new ArgumentException("Choose a supported local voice name.", nameof(Voice));
        LocalPath(Executable);
        LocalPath(Whisper.Executable);
        LocalPath(Whisper.ModelPath);
        if (Whisper.Ffmpeg != null)
            LocalPath(Whisper.Ffmpeg);
        if (!File.Exists(Executable) || OperatingSystem.IsWindows() && !Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a trusted local speech executable.", nameof(Executable));
        return new TranscriptionClient(Whisper);
    }

    private static void LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path is ['/' or '\\', '/' or '\\', ..])
            throw new ArgumentException("Choose local speech files by absolute path.");
    }
}

/// <summary>Native diagnostics, text, audio and peer information are omitted.</summary>
public sealed class SpeechException(string message) : Exception(message);
