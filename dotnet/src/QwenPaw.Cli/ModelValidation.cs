using System.Globalization;
using QwenPaw.ModelChecks;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task CheckModelAsync(string id, List<string> args)
    {
        int timeout = int.Parse(Option(args, "--timeout") ?? "120", CultureInfo.InvariantCulture);
        var probes = ModelProbe.Text;
        if (Flag(args, "--all")) probes = ModelProbe.All | ModelProbe.Video;
        if (Flag(args, "--tools")) probes |= ModelProbe.Tools;
        if (Flag(args, "--image")) probes |= ModelProbe.Image;
        if (Flag(args, "--video")) probes |= ModelProbe.Video;
        if (Flag(args, "--structured")) probes |= ModelProbe.Structured;
        if (args.Count > 0) throw new ArgumentException("Choose --all, --tools, --image, --video or --structured.");
        var selected = host.Provider(id);
        var report = await host.CheckModelAsync(Agent.Id, selected, probes, timeout,
            item => Console.Error.WriteLine($"{item.Probe} · {item.Status} · {item.ElapsedMilliseconds} ms"), token);
        Json(report);
    }
}
