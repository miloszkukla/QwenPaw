using System.Diagnostics;
using QwenPaw.Media;
using QwenPaw.Telephony;
using static QwenPaw.Speech.Tests.SpeechFixture;

namespace QwenPaw.Speech.Tests;

public sealed class NativeSpeechTests
{
    [PosixTheory]
    [InlineData(SpeechBackend.EspeakNg, "en-us+f2")]
    [InlineData(SpeechBackend.FfmpegFlite, "kal16")]
    public async Task VoiceTextStaysInPrivateStagingAndNeverEntersArguments(SpeechBackend backend, string voice)
    {
        using var fixture = new SpeechFixture(voice: """
            test -s speech.md
            test "$TMPDIR" = "$PWD"
            if env | grep -Eq '^(HOME|DOTNET_ROOT|LD_PRELOAD|SIP_BRIDGE_TOKEN|HTTP_PROXY)='; then exit 9; fi
            printf '%s' "$PWD" > "$root/directory"
            printf '%s\n' "$@" > "$root/arguments"
            cp speech.md "$root/read.md"
            head -c 1200000 /dev/zero >&2
            cat "$root/fixture.pcm"
            """);
        short[] original = Enumerable.Range(0, 321).Select(i => (short)(i - 180)).ToArray();
        var wave = PhoneAudioTests.Wave(original, 8000, streaming: true);
        await File.WriteAllBytesAsync(fixture.FilePath("fixture.pcm"), backend == SpeechBackend.EspeakNg ? wave : wave[44..]);
        ISipSpeech speech = new LocalSipSpeech(fixture.Options with { Backend = backend, Voice = voice });
        const string input = "Hello   🙂\n private-reply ' \\ : , [sample] --version";
        var blocks = await speech.SynthesizeAsync(Call, input, default).ToArrayAsync();
        Assert.Equal([160, 160, 1], blocks.Select(x => x.Length));
        Assert.Equal(original, blocks.SelectMany(x => x.ToArray()));
        Assert.Equal("Hello private-reply ' \\ : , [sample] --version", await File.ReadAllTextAsync(fixture.FilePath("read.md")));
        string[] args = await File.ReadAllLinesAsync(fixture.FilePath("arguments"));
        Assert.DoesNotContain(args, arg => arg.Contains("private", StringComparison.Ordinal));
        if (backend == SpeechBackend.EspeakNg)
            Assert.Equal(["--stdout", "-b", "1", "-v", voice, "-f", "speech.md"], args);
        else
        {
            Assert.Contains("flite=textfile=speech.md:voice=kal16", args);
            Assert.Contains("file,pipe", args);
            Assert.Equal("pipe:1", args[^1]);
        }
        var dir = await File.ReadAllTextAsync(fixture.FilePath("directory"));
        Assert.StartsWith("qwenpaw-speech-", Path.GetFileName(dir));
        Assert.False(Directory.Exists(dir));
    }

    [PosixFact]
    public async Task WhisperReceivesOnlyNormalizedPcmAndOneFinalResultPerUtterance()
    {
        using var fixture = new SpeechFixture(recognition: """
            test "$#" -eq 8
            test "$1" = "--no-prints" && test "$2" = "--no-timestamps"
            test "$3" = "--model" && test "$4" = "$root/test model.bin"
            test "$5" = "--language" && test "$6" = "en"
            test "$7" = "--file" && test "$8" = "$PWD/voice.wav"
            printf '%s\n' "$PWD" >> "$root/directories"
            cp "$8" "$root/last.wav"
            printf '  Synthetic transcript. \n'
            """);
        var speech = new LocalSipSpeech(fixture.Options);
        var results = await speech.RecognizeAsync(Call, Source([.. Phrase, .. new short[4800], .. Phrase])).ToArrayAsync();
        Assert.Equal(["", "Synthetic transcript.", "", "Synthetic transcript."], results);
        Assert.Equal(PhoneAudio.WhisperWave(Phrase), await File.ReadAllBytesAsync(fixture.FilePath("last.wav")));
        var dirs = await File.ReadAllLinesAsync(fixture.FilePath("directories"));
        Assert.Equal(2, dirs.Distinct().Count());
        Assert.All(dirs, path => Assert.False(Directory.Exists(path)));
    }

    [PosixTheory]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("[Silence]")]
    public async Task WhisperSilenceMarkersDoNotStartAnAgentTurn(string marker)
    {
        using var fixture = new SpeechFixture(recognition: "printf '%s' '" + marker + "'");
        var speech = new LocalSipSpeech(fixture.Options);
        var results = await speech.RecognizeAsync(Call, Source()).ToArrayAsync();
        Assert.Equal("", Assert.Single(results));
    }

    [PosixFact]
    public async Task ConcurrentCallsKeepTheirUtterancesSeparateAndLimitModelProcesses()
    {
        using var fixture = new SpeechFixture(recognition: """
            mkdir "$root/recognizing"
            if cmp -s "$8" "$root/left.wav"; then printf left; else printf right; fi
            sleep 0.1
            rmdir "$root/recognizing"
            """);
        await File.WriteAllBytesAsync(fixture.FilePath("left.wav"), PhoneAudio.WhisperWave(Phrase));
        var adapter = new LocalSipSpeech(fixture.Options);
        var left = adapter.RecognizeAsync(Call, Source()).ToArrayAsync().AsTask();
        var right = adapter.RecognizeAsync(Call with { CallId = "other" },
            Source(Enumerable.Repeat((short)-1600, 1600).ToArray())).ToArrayAsync().AsTask();
        await Task.WhenAll(left, right);
        Assert.Equal(["", "left"], await left);
        Assert.Equal(["", "right"], await right);
    }

    [PosixTheory]
    [InlineData("exit")]
    [InlineData("invalid")]
    [InlineData("empty")]
    [InlineData("silent")]
    [InlineData("overflow")]
    public async Task InvalidOutputAndNativeErrorsNeverEmitPartialSpeechOrPrivateDiagnostics(string failure)
    {
        var script = failure switch
        {
            "exit" => "cat speech.md >&2; printf '\\001\\003'; exit 2",
            "invalid" => "printf 'x'",
            "empty" => "exit 0",
            "silent" => "head -c 1000 /dev/zero",
            _ => "head -c 1600000 /dev/zero"
        };
        using var fixture = new SpeechFixture(voice: "printf '%s' \"$PWD\" > \"$root/directory\"\n" + script);
        var adapter = new LocalSipSpeech(fixture.Options with { Backend = SpeechBackend.FfmpegFlite });
        int frames = 0;
        var error = await Assert.ThrowsAsync<SpeechException>(async () =>
        {
            await foreach (var _ in adapter.SynthesizeAsync(Call, "private speech text"))
                frames++;
        });
        Assert.Equal(0, frames);
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(Directory.Exists(await File.ReadAllTextAsync(fixture.FilePath("directory"))));
    }

    [PosixFact]
    public async Task OversizedTranscriptsAreRejectedBeforeDelivery()
    {
        using var fixture = new SpeechFixture(recognition: "head -c 65537 /dev/zero | tr '\\000' x");
        var adapter = new LocalSipSpeech(fixture.Options);
        await Assert.ThrowsAsync<SpeechException>(() => adapter.RecognizeAsync(Call, Source()).ToArrayAsync().AsTask());
    }

    [PosixTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationReapsTheNativeProcessAndRemovesAllStagedData(bool recognize)
    {
        using var fixture = new SpeechFixture(voice: Wait, recognition: Wait);
        var adapter = new LocalSipSpeech(fixture.Options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task operation = recognize ? adapter.RecognizeAsync(Call, Source(), stop.Token).ToArrayAsync().AsTask()
            : adapter.SynthesizeAsync(Call, "private reply", stop.Token).ToArrayAsync().AsTask();
        var marker = fixture.FilePath("started");
        while (!File.Exists(marker))
            await Task.Delay(10, stop.Token);
        string[] lines = await File.ReadAllLinesAsync(marker, stop.Token);
        Assert.True(File.Exists(Path.Combine(lines[0], recognize ? "voice.wav" : "speech.md")));
        using var child = Process.GetProcessById(int.Parse(lines[1]));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.True(child.HasExited);
        Assert.False(Directory.Exists(lines[0]));
    }

    [PosixFact]
    public async Task SynthesisDeadlineStopsAnUnresponsiveTool()
    {
        using var fixture = new SpeechFixture(voice: Wait);
        var adapter = new LocalSipSpeech(fixture.Options with { TimeoutSeconds = 1 });
        await Assert.ThrowsAsync<TimeoutException>(() => adapter.SynthesizeAsync(Call, "hello").ToArrayAsync().AsTask());
        var lines = await File.ReadAllLinesAsync(fixture.FilePath("started"));
        Assert.False(Directory.Exists(lines[0]));
    }

    [PosixFact]
    public async Task InterruptionDuringPlaybackDiscardsRemainingFrames()
    {
        using var fixture = new SpeechFixture(voice: "cat \"$root/wave\"");
        await File.WriteAllBytesAsync(fixture.FilePath("wave"), PhoneAudioTests.Wave(Phrase, 8000));
        var adapter = new LocalSipSpeech(fixture.Options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var blocks = adapter.SynthesizeAsync(Call, "hello").GetAsyncEnumerator(stop.Token);
        Assert.True(await blocks.MoveNextAsync());
        Assert.Equal(160, blocks.Current.Length);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocks.MoveNextAsync().AsTask());
    }

    [PosixFact]
    public async Task CancelledInputNeverStartsAnyProcess()
    {
        using var fixture = new SpeechFixture(voice: Wait, recognition: Wait);
        var adapter = new LocalSipSpeech(fixture.Options);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            adapter.RecognizeAsync(Call, Source(), new(true)).ToArrayAsync().AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            adapter.SynthesizeAsync(Call, "hello", new(true)).ToArrayAsync().AsTask());
        Assert.False(File.Exists(fixture.FilePath("started")));
    }
}
