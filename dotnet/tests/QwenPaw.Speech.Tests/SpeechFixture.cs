using QwenPaw.Media;
using QwenPaw.Telephony;

namespace QwenPaw.Speech.Tests;

internal sealed class PosixFactAttribute : FactAttribute
{
    public PosixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "The executable fixture uses a POSIX shell.";
    }
}

internal sealed class PosixTheoryAttribute : TheoryAttribute
{
    public PosixTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "The executable fixture uses a POSIX shell.";
    }
}

internal sealed class SpeechFixture : IDisposable
{
    internal static readonly SipCall Call = new("private-call", "private-from", "private-to");
    internal static readonly short[] Phrase = Enumerable.Repeat((short)1500, 1600).ToArray();
    internal const string Wait =
        """
        printf '%s\n%s\n' "$PWD" "$$" > "$root/atomic"
        mv "$root/atomic" "$root/started"
        exec /bin/sleep 120
        """;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-native-speech-");
    internal string FilePath(string name) => Path.Combine(_root.FullName, name);
    internal SipSpeechOptions Options { get; }

    internal SpeechFixture(string voice = "exit 5", string recognition = "exit 7")
    {
        var model = FilePath("test model.bin");
        File.WriteAllBytes(model, [10]);
        var whisper = new WhisperOptions(Executable("whisper fixture", recognition), model, "en", TimeoutSeconds: 20);
        Options = new(whisper, Executable("speech fixture", voice), TimeoutSeconds: 20);
    }

    private string Executable(string name, string script)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var path = FilePath(name);
        File.WriteAllText(path, "#!/bin/sh\nset -eu\nroot=$(dirname \"$0\")\n" + script.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return path;
    }

    internal static IAsyncEnumerable<ReadOnlyMemory<short>> Source(short[]? samples = null) =>
        new ReadOnlyMemory<short>[] { samples ?? Phrase }.ToAsyncEnumerable();

    public void Dispose() => _root.Delete(true);
}
