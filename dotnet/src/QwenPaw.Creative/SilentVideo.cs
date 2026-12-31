using System.ComponentModel;
using System.Diagnostics;

namespace QwenPaw.Creative;

internal static class SilentVideo
{
    // Wan 2.7 can add its own sound even without an audio input. Copy only the video stream into a new MP4.
    internal static async Task<byte[]> CopyAsync(string executable, byte[] input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var directory = Directory.CreateTempSubdirectory("qwenpaw-wan-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "input.mp4"), input, limit.Token)
                .ConfigureAwait(false);
            await RemuxAsync(executable, directory.FullName, limit.Token).ConfigureAwait(false);
            var file = new FileInfo(Path.Combine(directory.FullName, "result.mp4"));
            if (!file.Exists || file.LinkTarget != null || file.Length is < 1 or > CreativeAsset.VideoLimit)
                throw new CreativeException("The selected video tool did not produce a bounded local MP4.");
            await using var source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            var output = new byte[(int)file.Length];
            await source.ReadExactlyAsync(output, limit.Token).ConfigureAwait(false);
            if (source.Length != output.Length)
                throw new CreativeException("The remuxed file changed during retrieval.");
            Mp4Tracks.Validate(output, silent: true);
            return output;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RemuxAsync(string executable, string directory, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "LANG" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" })
            start.Environment[name] = directory;
        foreach (string value in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-n", "-protocol_whitelist", "file",
            "-enable_drefs", "0", "-use_absolute_path", "0", "-f", "mov", "-i", "input.mp4",
            "-map", "0:v:0", "-c:v", "copy", "-an", "-sn", "-dn", "-map_metadata", "-1",
            "-map_chapters", "-1", "-fs", "33554433", "-f", "mp4", "result.mp4"
        })
            start.ArgumentList.Add(value);

        using var process = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        if (!process.Start())
            throw new CreativeException("The selected video tool did not start.");
        using var registration = token.Register(Stop);
        try
        {
            process.StandardInput.Close();
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, token), process.WaitForExitAsync(token))
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new CreativeException("The selected video tool could not remove audio.");
        }
        catch
        {
            Stop();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5))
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
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        }
    }
}
