using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace QwenPaw.Speech;

internal static class NativeVoice
{
    internal static string Clean(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(text), "Limit each spoken reply to 4,096 characters.");
        var result = new StringBuilder(text.Length);
        bool gap = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                gap = result.Length > 0;
                continue;
            }
            if (char.IsControl(c))
                throw new ArgumentException("Control characters are not allowed in spoken replies.", nameof(text));
            if (char.IsSurrogate(c) || c is '\u200d' or >= '\ufe00' and <= '\ufe0f' or
                >= '\u23e9' and <= '\u23fa' or >= '\u2702' and <= '\u27b0')
                continue;
            if (gap)
                result.Append(' ');
            result.Append(c);
            gap = false;
        }
        if (result.Length == 0)
            throw new ArgumentException("The reply has no speakable text.", nameof(text));
        return result.ToString();
    }

    internal static async Task<short[]> SpeakAsync(SipSpeechOptions options, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var directory = Directory.CreateTempSubdirectory("qwenpaw-speech-");
            try
            {
                // Both tools read text as data. It never becomes a command argument or part of an FFmpeg filter.
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "speech.md"), text,
                    new UTF8Encoding(false, true), token).ConfigureAwait(false);
                var pcm = await RunAsync(options, directory.FullName, token).ConfigureAwait(false);
                if (!pcm.Any(sample => sample != 0))
                    throw new SpeechException("Local speech synthesis returned only silence.");
                return pcm;
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            Win32Exception or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new SpeechException("Local speech synthesis failed. Check the trusted executable and voice.");
        }
    }

    private static async Task<short[]> RunAsync(SipSpeechOptions options, string directory, CancellationToken token)
    {
        bool wave = options.Backend == SpeechBackend.EspeakNg;
        string[] arguments = wave
            ? ["--stdout", "-b", "1", "-v", options.SelectedVoice, "-f", "speech.md"]
            : ["-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe",
               "-f", "lavfi", "-i", "flite=textfile=speech.md:voice=" + options.SelectedVoice,
               "-vn", "-ac", "1", "-ar", "8000", "-acodec", "pcm_s16le", "-threads", "1",
               "-filter_threads", "1", "-t", "91", "-f", "s16le", "pipe:1"];
        var start = new ProcessStartInfo(options.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "LANG" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" })
            start.Environment[name] = directory;
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        if (!process.Start())
            throw new SpeechException("The selected speech tool could not start.");
        using var stop = token.Register(Stop);
        Task drain = Task.CompletedTask;
        try
        {
            process.StandardInput.Close();
            drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            int maximum = wave ? PhoneAudio.WaveLimit : PhoneAudio.RawLimit;
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            while (await process.StandardOutput.BaseStream.ReadAsync(buffer, token).ConfigureAwait(false) is int read && read > 0)
            {
                if (read > maximum - output.Length)
                    throw new SpeechException("The synthesized reply exceeds the local audio limit.");
                output.Write(buffer, 0, read);
            }
            await Task.WhenAll(drain, process.WaitForExitAsync(token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new SpeechException("The local voice could not synthesize this reply.");
            var bytes = output.GetBuffer().AsSpan(0, (int)output.Length);
            return wave ? PhoneAudio.Wave(bytes, token) : PhoneAudio.Raw(bytes, token);
        }
        catch
        {
            Stop();
            await Task.WhenAll(drain, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            throw;
        }

        void Stop()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
    }
}
