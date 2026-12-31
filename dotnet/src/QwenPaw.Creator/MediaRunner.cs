using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Creator;

/// <summary>Trusted host binaries, literal argument vectors and fixed private filenames.</summary>
internal sealed class MediaRunner(string editor, string folder)
{
    internal sealed record Probe(bool Video, bool Audio, bool Subtitles, int DurationMs);

    internal static string Demuxer(CreatorAsset asset) => asset.MediaType switch
    {
        "video/mp4" or "video/quicktime" => "mov",
        "video/webm" => "matroska",
        "audio/wav" => "wav",
        "audio/mpeg" => "mp3",
        "image/png" or "image/jpeg" or "image/webp" => "image2",
        _ => throw new ArgumentException("Choose a supported local media asset.")
    };

    internal async Task<Probe> InspectAsync(string file, string demuxer, CancellationToken token)
    {
        string probe = Path.Combine(Path.GetDirectoryName(editor)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe))
            throw new InvalidOperationException("Configure FFmpeg and FFprobe in the same trusted directory for video export.");
        var result = await RunAsync(probe, ["-v", "error", "-max_alloc", "134217728", "-protocol_whitelist", "file",
            "-f", demuxer, "-show_entries", "stream=codec_type,width,height:format=duration", "-of", "json", file], token);
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        bool video = false, audio = false, subtitles = false;
        foreach (var stream in root.GetProperty("streams").EnumerateArray())
        {
            switch (stream.GetProperty("codec_type").GetString())
            {
                case "video":
                    if (!stream.TryGetProperty("width", out var w) || !stream.TryGetProperty("height", out var h) ||
                        w.GetInt32() is <= 0 or > 16384 || h.GetInt32() is <= 0 or > 16384 ||
                        (long)w.GetInt32() * h.GetInt32() > 36_000_000)
                        throw new InvalidDataException("A video source exceeds its supported dimensions.");
                    video = true;
                    break;
                case "audio": audio = true; break;
                case "subtitle": subtitles = true; break;
            }
        }
        if (!root.GetProperty("format").TryGetProperty("duration", out var duration) ||
            !double.TryParse(duration.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double seconds) ||
            !double.IsFinite(seconds) || seconds is <= 0 or > 86400)
            throw new InvalidDataException("A source has no usable media duration.");
        return new(video, audio, subtitles, (int)Math.Round(seconds * 1000));
    }

    internal Task<string> EncodeAsync(IReadOnlyList<string> arguments, CancellationToken token) =>
        RunAsync(editor, arguments, token);

    private async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        foreach (string key in new[] { "HOME", "TEMP", "TMP", "TMPDIR" }) info.Environment[key] = folder;
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the configured media binary.");
        process.StandardInput.Close();
        var stdout = CaptureAsync(process.StandardOutput, token);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException("Local media processing failed. Verify the sources and installed FFmpeg codecs.");
            return await stdout.ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        }
    }

    private static async Task<string> CaptureAsync(StreamReader stream, CancellationToken token)
    {
        var result = new StringBuilder();
        char[] chunk = new char[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (result.Length <= 64 * 1024) result.Append(chunk, 0, read);
        }
        if (result.Length > 64 * 1024) throw new InvalidDataException("Media inspection returned too much data.");
        return result.ToString();
    }
}
