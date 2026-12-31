using System.Globalization;
using System.Text;

namespace QwenPaw.Creator;

public sealed partial class CreatorService
{
    private const int MaxRenderBytes = 64 * 1024 * 1024;
    public bool CanRenderVideo => ffmpegPath != null && File.Exists(ffmpegPath) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(ffmpegPath)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"));

    private static string Seconds(int ms) => (ms / 1000m).ToString("0.000", CultureInfo.InvariantCulture);

    private async Task<byte[]> RenderAsync(CreatorProject project, CancellationToken token)
    {
        if (!CanRenderVideo)
            throw new InvalidOperationException("Set up local FFmpeg and FFprobe before rendering a video.");
        if (project.Timeline.Length is 0 or > 24 || project.DurationMs > 600_000 ||
            (long)project.Width * project.Height * project.DurationMs > 1280L * 720 * 600_000)
            throw new ArgumentException("Render between one and 24 shots up to ten minutes at 720p or an equivalent pixel budget.");
        token.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var folder = Directory.CreateTempSubdirectory("paw-render-");
        try
        {
            var runner = new MediaRunner(ffmpegPath!, folder.FullName);
            var probes = new Dictionary<string, MediaRunner.Probe>(StringComparer.Ordinal);
            foreach (string id in UsedIds(project.Timeline).Distinct())
            {
                var asset = Asset(project, id);
                byte[] source = await ReadMediaAsync(project.Id, asset, budget.Token).ConfigureAwait(false);
                var name = MediaName(asset);
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, name), source, budget.Token).ConfigureAwait(false);
                if (asset.Kind == CreatorAssetKind.Image) continue;
                var probe = await runner.InspectAsync(name, MediaRunner.Demuxer(asset), budget.Token).ConfigureAwait(false);
                if (asset.Kind == CreatorAssetKind.Video && !probe.Video || asset.Kind == CreatorAssetKind.Audio && !probe.Audio)
                    throw new InvalidDataException("A selected source has no usable media track.");
                probes.Add(id, probe);
            }
            byte[] subtitles = Subtitles(project);
            if (subtitles.Length != 0)
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "captions.srt"), subtitles, budget.Token);
            var arguments = RenderArguments(project, probes, subtitles.Length != 0);
            await runner.EncodeAsync(arguments, budget.Token).ConfigureAwait(false);
            string result = Path.Combine(folder.FullName, "cut.mp4");
            if (new FileInfo(result).Length is <= 0 or >= MaxRenderBytes)
                throw new InvalidDataException("The finished cut is empty or exceeds 64 MiB.");
            var output = await runner.InspectAsync("cut.mp4", "mov", budget.Token).ConfigureAwait(false);
            if (!output.Video || !output.Audio || subtitles.Length != 0 && !output.Subtitles ||
                Math.Abs(output.DurationMs - project.DurationMs) > 160)
                throw new InvalidDataException("The rendered tracks or duration differ from the approved timeline.");
            return await File.ReadAllBytesAsync(result, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Local rendering exceeded its three-minute budget.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static List<string> RenderArguments(CreatorProject project, Dictionary<string, MediaRunner.Probe> probes,
        bool subtitles)
    {
        List<string> args = ["-nostdin", "-v", "error", "-n", "-max_alloc", "134217728",
            "-filter_threads", "1", "-filter_complex_threads", "1"];
        int input = 0;
        int AddInput(CreatorAsset source, int start, int duration)
        {
            args.AddRange(["-protocol_whitelist", "file", "-threads", "1", "-f", MediaRunner.Demuxer(source)]);
            if (source.Kind != CreatorAssetKind.Audio)
                args.AddRange(["-max_pixels", "36000000"]);
            if (source.Kind == CreatorAssetKind.Image)
                args.AddRange(["-loop", "1", "-framerate", "30", "-pattern_type", "none"]);
            else if (start != 0)
                args.AddRange(["-ss", Seconds(start)]);
            args.AddRange(["-t", Seconds(duration), "-i", MediaName(source)]);
            return input++;
        }

        // Only validated dimensions, indexes and offsets are used to construct filters.
        // Subtitles are passed as a separate SRT stream, never as filter expressions.
        var filters = new StringBuilder();
        var join = new StringBuilder();
        for (int i = 0; i < project.Timeline.Length; i++)
        {
            var shot = project.Timeline[i];
            var source = Asset(project, shot.AssetId);
            probes.TryGetValue(source.Id, out var probe);
            if (probe != null && (shot.StartMs >= probe.DurationMs || shot.StartMs + shot.DurationMs > probe.DurationMs + 50))
                throw new ArgumentException("A trim extends beyond its source video.");
            int video = AddInput(source, shot.StartMs, shot.DurationMs);
            string duration = Seconds(shot.DurationMs);
            string size = $"{project.Width}:{project.Height}";
            filters.Append($"[{video}:v:0]setpts=PTS-STARTPTS,scale={size}:force_original_aspect_ratio=decrease:")
                .Append($"force_divisible_by=2,pad={size}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,")
                .Append($"format=yuv420p,trim=duration={duration}[v{i}];");

            int? audio = !shot.Mute && probe?.Audio == true ? video : null;
            if (shot.AudioAssetId != null)
            {
                var sound = Asset(project, shot.AudioAssetId);
                if (shot.AudioStartMs >= probes[sound.Id].DurationMs)
                    throw new ArgumentException("An audio offset is beyond the selected source.");
                audio = AddInput(sound, shot.AudioStartMs, shot.DurationMs);
            }
            if (audio == null) filters.Append("anullsrc=r=48000:cl=stereo,");
            else filters.Append($"[{audio}:a:0]aresample=48000,aformat=channel_layouts=stereo,apad,");
            filters.Append($"atrim=duration={duration},asetpts=PTS-STARTPTS[a{i}];");
            join.Append($"[v{i}][a{i}]");
        }
        filters.Append(join).Append($"concat=n={project.Timeline.Length}:v=1:a=1[video][audio]");
        if (subtitles) args.AddRange(["-protocol_whitelist", "file", "-f", "srt", "-i", "captions.srt"]);
        args.AddRange(["-filter_complex", filters.ToString(), "-map", "[video]", "-map", "[audio]"]);
        if (subtitles) args.AddRange(["-map", $"{input}:s:0", "-c:s", "mov_text", "-disposition:s:0", "default"]);
        args.AddRange(["-map_metadata", "-1", "-map_chapters", "-1", "-t", Seconds(project.DurationMs),
            "-c:v", "libx264", "-threads", "2", "-preset", "veryfast", "-crf", "21", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", "-fs", MaxRenderBytes.ToString(CultureInfo.InvariantCulture),
            "-f", "mp4", "cut.mp4"]);
        return args;
    }
}
