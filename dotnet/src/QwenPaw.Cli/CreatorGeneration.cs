using QwenPaw.Creative;
using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task GenerateAsync(List<string> args, string? ffmpeg)
    {
        var prompt = Option(args, "--prompt") ?? throw new ArgumentException("Supply --prompt with the requested description.");
        var key = Option(args, "--key-variable") ?? throw new ArgumentException("Supply --key-variable NAME.");
        var ids = Option(args, "--images")?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        var approval = Option(args, "--confirm");
        var endpoint = Option(args, "--endpoint");
        int? timeout = Option(args, "--timeout") is { } time ? int.Parse(time) : null;
        var size = Option(args, "--size");
        var quality = Option(args, "--quality");
        var model = Option(args, "--model");
        var negative = Option(args, "--negative");
        var extend = !Flag(args, "--no-extend");
        var count = int.Parse(Option(args, "--count") ?? "1");
        var seconds = int.Parse(Option(args, "--seconds") ?? "5");
        var resolution = Option(args, "--resolution") ?? "720P";
        var ratio = Option(args, "--ratio") ?? "16:9";
        if (args.Count != 2) throw new ArgumentException("Supply a project and one Creator generation operation.");
        var (provider, mode) = args[1] switch
        {
            "gpt" => (CreativeProvider.GptImage2, CreationMode.Image),
            "qwen" => (CreativeProvider.QwenImage, CreationMode.Image),
            "wan-text" => (CreativeProvider.Wan27, CreationMode.TextVideo),
            "wan-frames" => (CreativeProvider.Wan27, CreationMode.FrameVideo),
            "wan-reference" => (CreativeProvider.Wan27, CreationMode.ReferenceVideo),
            _ => throw new ArgumentException("Choose gpt, qwen, wan-text, wan-frames or wan-reference.")
        };
        var connection = new CreativeOptions(provider, key, endpoint, timeout, ffmpeg == null ? null : Path.GetFullPath(ffmpeg));
        var request = new CreationRequest(connection, mode, prompt, size, count, quality, model, negative, extend,
            resolution, ratio, seconds);
        var plan = await host.PrepareCreationAsync(Agent.Id, args[0], request, ids, token);
        if (approval == null)
        {
            Json(new
            {
                plan.Review,
                plan.Sha256,
                next = "Review the destination and inputs. Repeat with --confirm <sha256> to submit. Provider charges may apply."
            });
            return;
        }
        var assets = await plan.SubmitAsync(approval, token);
        Json(new { assets, project = plan.Review.ProjectId });
    }
}
