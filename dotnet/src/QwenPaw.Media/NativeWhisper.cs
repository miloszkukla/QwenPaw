using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace QwenPaw.Media;

internal static class NativeWhisper
{
    internal static void Validate(WhisperOptions options)
    {
        MediaTransport.Validate("whisper", null, options.TimeoutSeconds);
        if (!TrustedExecutable(options.Executable) || options.Ffmpeg != null && !TrustedExecutable(options.Ffmpeg))
            throw new ArgumentException("Choose each trusted native executable by absolute path.");
        if (!Path.IsPathFullyQualified(options.ModelPath) || !File.Exists(options.ModelPath))
            throw new ArgumentException("Choose a local whisper.cpp model file by absolute path.");
    }

    private static bool TrustedExecutable(string path) =>
        Path.IsPathFullyQualified(path) && File.Exists(path) &&
        (!OperatingSystem.IsWindows() || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    internal static async Task<string> TranscribeAsync(WhisperOptions options, byte[] data, string format,
        CancellationToken token)
    {
        if (options.Ffmpeg == null && format is not ("wav" or "flac" or "mp3" or "ogg"))
            throw new MediaException("Configure FFmpeg for this audio format or choose a 16 kHz WAV file.");

        var temp = Directory.CreateTempSubdirectory("qwenpaw-whisper-");
        try
        {
            var input = Path.Combine(temp.FullName, "voice." + format);
            await File.WriteAllBytesAsync(input, data, token).ConfigureAwait(false);
            if (options.Ffmpeg != null)
            {
                // Force the selected audio demuxer. Never let a playlist choose another resource.
                string demuxer = format switch { "webm" => "matroska", "m4a" => "mov", _ => format };
                string wave = Path.Combine(temp.FullName, "converted.wav");
                await RunAsync(options.Ffmpeg, temp.FullName,
                    ["-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file",
                     "-f", demuxer, "-i", input, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000",
                     "-threads", "1", "-c:a", "pcm_s16le", "-t", "1801", "-fs", "58100000", "-f", "wav", wave],
                    token).ConfigureAwait(false);
                // Allow WAV metadata, but detect the extra second instead of silently truncating long audio.
                if (new FileInfo(wave).Length is <= 44 or > 57_610_240)
                    throw new MediaException("Choose a nonempty audio clip up to 30 minutes long.");
                input = wave;
            }

            var bytes = await RunAsync(options.Executable, temp.FullName,
                ["--no-prints", "--no-timestamps", "--model", options.ModelPath, "--language",
                 options.Language ?? "auto", "--file", input], token).ConfigureAwait(false);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task<byte[]> RunAsync(string executable, string directory, string[] arguments,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "LANG" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new MediaException("The selected audio tool could not start.");
        using var registration = token.Register(Stop);
        try
        {
            process.StandardInput.Close();
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            byte[] output = await MediaTransport.ReadAsync(process.StandardOutput.BaseStream, 1_048_576, token)
                .ConfigureAwait(false);
            await Task.WhenAll(drain, process.WaitForExitAsync(token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new MediaException("Audio processing failed. Check the input, model and executable.");
            return output;
        }
        catch
        {
            Stop();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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
