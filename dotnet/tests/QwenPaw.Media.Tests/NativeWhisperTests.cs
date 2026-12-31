using System.Diagnostics;
using QwenPaw.Core;

namespace QwenPaw.Media.Tests;

public sealed class NativeWhisperTests
{
    private static readonly Attachment Voice = new("../../a.wav", "audio/wav", "AQID");

    private sealed class PosixFactAttribute : FactAttribute
    {
        public PosixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "The executable fixture uses a POSIX shell.";
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("paw-whisper-test-");
        public string Record => Path.Combine(_temp.FullName, "record");
        public WhisperOptions Options { get; }

        public Fixture(string script)
        {
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();
            string executable = Path.Combine(_temp.FullName, "whisper fixture");
            string model = Path.Combine(_temp.FullName, "my model.bin");
            File.WriteAllBytes(model, [10]);
            File.WriteAllText(executable, "#!/bin/sh\nset -eu\nroot=$(dirname \"$0\")\n" + script.ReplaceLineEndings("\n"));
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Options = new(executable, model);
        }

        public void Dispose() => _temp.Delete(recursive: true);
    }

    [Fact]
    public void RequiresAbsoluteExistingExecutableAndModelPaths()
    {
        var options = new WhisperOptions(Environment.ProcessPath!, Environment.ProcessPath!);
        Assert.Throws<ArgumentException>(() => new TranscriptionClient(options with { Executable = "whisper-cli" }));
        Assert.Throws<ArgumentException>(() => new TranscriptionClient(options with { ModelPath = "model.bin" }));
        Assert.Throws<ArgumentException>(() => new TranscriptionClient(options with { Ffmpeg = "ffmpeg" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranscriptionClient(options with { TimeoutSeconds = 0 }));
    }

    [Fact]
    public async Task WebmRequiresAnExplicitConverter()
    {
        var client = new TranscriptionClient(new WhisperOptions(Environment.ProcessPath!, Environment.ProcessPath!));
        var error = await Assert.ThrowsAsync<MediaException>(() =>
            client.TranscribeAsync(Voice with { MediaType = "audio/webm" }));
        Assert.Contains("FFmpeg", error.Message);
    }

    [PosixFact]
    public async Task UsesSeparateArgumentsSanitizedEnvironmentAndPrivateStaging()
    {
        using var fixture = new Fixture("""
            test "$#" -eq 8
            test "$1" = "--no-prints" && test "$2" = "--no-timestamps"
            test "$3" = "--model" && test "$4" = "$root/my model.bin"
            test "$5" = "--language" && test "$6" = "auto"
            test "$7" = "--file" && test "$8" = "$PWD/voice.wav"
            test -s "$8"
            if env | grep -Eq '^(HOME|DOTNET_ROOT|LD_PRELOAD)='; then exit 7; fi
            printf '%s' "$PWD" > "$root/record"
            printf 'unrelated log\n' >&2
            printf '\n hello, world \n'
            """);
        var client = new TranscriptionClient(fixture.Options);
        Assert.Equal("hello, world", await client.TranscribeAsync(Voice));
        var staged = await File.ReadAllTextAsync(fixture.Record);
        Assert.StartsWith("qwenpaw-whisper-", Path.GetFileName(staged));
        Assert.False(Directory.Exists(staged));
    }

    [PosixFact]
    public async Task CancellationKillsTheRecognizerAndRemovesAudioBeforeReturning()
    {
        using var fixture = new Fixture("""
            printf '%s\n%s\n' "$PWD" "$$" > "$root/pending"
            mv "$root/pending" "$root/record"
            exec sleep 120
            """);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new TranscriptionClient(fixture.Options);
        var task = client.TranscribeAsync(Voice, stop.Token);
        while (!File.Exists(fixture.Record))
            await Task.Delay(10, stop.Token);
        var lines = await File.ReadAllLinesAsync(fixture.Record, stop.Token);
        string staged = lines[0];
        Assert.True(File.Exists(Path.Combine(staged, "voice.wav")));
        using var child = Process.GetProcessById(int.Parse(lines[1]));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(child.HasExited);
        Assert.False(Directory.Exists(staged));
    }

    [PosixFact]
    public async Task FailedNativeDiagnosticIsNotSharedAndAudioIsRemoved()
    {
        using var fixture = new Fixture("""
            printf '%s' "$PWD" > "$root/record"
            printf 'private diagnostic' >&2
            printf 'private transcript'
            exit 7
            """);
        var error = await Assert.ThrowsAsync<MediaException>(() => new TranscriptionClient(fixture.Options)
            .TranscribeAsync(Voice));
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(Directory.Exists(await File.ReadAllTextAsync(fixture.Record)));
    }

    [PosixFact]
    public async Task LimitsNativeOutputAndDrainsDiagnosticPipeConcurrently()
    {
        using var fixture = new Fixture("""
            printf '%s' "$PWD" > "$root/record"
            head -c 1200000 /dev/zero >&2
            head -c 1200000 /dev/zero
            """);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<MediaException>(() => new TranscriptionClient(fixture.Options)
            .TranscribeAsync(Voice, stop.Token));
        Assert.Contains("size limit", error.Message);
        Assert.False(Directory.Exists(await File.ReadAllTextAsync(fixture.Record)));
    }
}
