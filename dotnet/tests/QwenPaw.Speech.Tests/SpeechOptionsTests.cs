using QwenPaw.Media;

namespace QwenPaw.Speech.Tests;

public sealed class SpeechOptionsTests
{
    private static readonly string Tool = Environment.ProcessPath!;
    private static readonly SipSpeechOptions Defaults = new(new WhisperOptions(Tool, Tool), Tool);

    [Fact]
    public void DefaultsRequireLocalExplicitToolsAndNoAmbientService()
    {
        Assert.Same(Defaults, Defaults.Validate());
        Assert.Equal("en", Defaults.SelectedVoice);
        Assert.Equal("slt", (Defaults with { Backend = SpeechBackend.FfmpegFlite }).Validate().SelectedVoice);
        Assert.Equal("en-us+f2", (Defaults with { Voice = "en-us+f2" }).Validate().Voice);
        Assert.Equal(500, Defaults.Threshold);
        Assert.Equal(600, Defaults.SilenceMilliseconds);
        Assert.Equal(20, Defaults.MaxUtteranceSeconds);
        Assert.Equal(30, Defaults.TimeoutSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ffmpeg")]
    [InlineData("./tool")]
    [InlineData("../model.bin")]
    [InlineData("https://example.invalid/voice")]
    [InlineData("//example.invalid/share/tool")]
    [InlineData(@"/\example.invalid/share/tool")]
    [InlineData(@"\/example.invalid/share/tool")]
    [InlineData(@"\\example.invalid\share\tool")]
    public void EveryPathRequiresExplicitLocalSelection(string path)
    {
        foreach (var options in new[]
        {
            Defaults with { Executable = path },
            Defaults with { Whisper = Defaults.Whisper with { Executable = path } },
            Defaults with { Whisper = Defaults.Whisper with { ModelPath = path } },
            Defaults with { Whisper = Defaults.Whisper with { Ffmpeg = path } }
        })
            Assert.ThrowsAny<ArgumentException>(() => new LocalSipSpeech(options));
    }

    [Fact]
    public void MissingToolsAreRejectedBeforeAnyCall()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");
        Assert.Throws<ArgumentException>(() => new LocalSipSpeech(Defaults with { Executable = missing }));
        Assert.Throws<ArgumentException>(() => new LocalSipSpeech(Defaults with
        {
            Whisper = Defaults.Whisper with { Executable = missing }
        }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--help")]
    [InlineData("en/../voice")]
    [InlineData("en;other")]
    [InlineData("en,amovie")]
    [InlineData("slt:textfile=name")]
    [InlineData("slt\n")]
    [InlineData("v x")]
    [InlineData("v\0x")]
    public void VoicesCannotSelectPathsSwitchesOrFilters(string voice)
    {
        foreach (var backend in Enum.GetValues<SpeechBackend>())
            Assert.Throws<ArgumentException>(() => (Defaults with { Voice = voice, Backend = backend }).Validate());
    }

    [Fact]
    public void FliteVoiceSelectionIsLimitedToKnownLocalNames()
    {
        foreach (var voice in new[] { "awb", "kal", "kal16", "rms", "slt" })
        {
            var options = Defaults with { Backend = SpeechBackend.FfmpegFlite, Voice = voice };
            Assert.Equal(voice, options.Validate().SelectedVoice);
        }
        Assert.Throws<ArgumentException>(() =>
            (Defaults with { Backend = SpeechBackend.FfmpegFlite, Voice = "en" }).Validate());
    }

    [Fact]
    public void TimingAndThresholdLimitsAreValidatedAtConstruction()
    {
        foreach (var options in new[]
        {
            Defaults with { Threshold = 0 }, Defaults with { Threshold = 32768 },
            Defaults with { MaxUtteranceSeconds = 0 }, Defaults with { MaxUtteranceSeconds = 31 },
            Defaults with { SilenceMilliseconds = 99 }, Defaults with { SilenceMilliseconds = 2010 },
            Defaults with { SilenceMilliseconds = 255 },
            Defaults with { MaxUtteranceSeconds = 1, SilenceMilliseconds = 1000 },
            Defaults with { TimeoutSeconds = 0 }, Defaults with { TimeoutSeconds = 121 },
            Defaults with { Backend = (SpeechBackend)999 },
            Defaults with { Whisper = Defaults.Whisper with { TimeoutSeconds = 0 } }
        })
            Assert.Throws<ArgumentOutOfRangeException>(() => new LocalSipSpeech(options));
    }

    [Fact]
    public void ReplyNormalizationPreservesWordsAndRemovesUnsupportedSpeechMarkup()
    {
        Assert.Equal("Hello 世界!", NativeVoice.Clean("   Hello \t 👩‍💻\n 世界! \u2702 \ufe0f"));
        Assert.Throws<ArgumentException>(() => NativeVoice.Clean("🚀 "));
        Assert.Throws<ArgumentException>(() => NativeVoice.Clean("message\u0001command"));
        Assert.Throws<ArgumentException>(() => NativeVoice.Clean("message\0hidden"));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeVoice.Clean(new string('a', 4097)));
    }
}
