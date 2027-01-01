using System.Globalization;
using QwenPaw.Host;
using QwenPaw.Scheduling;
using QwenPaw.Speech;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task HeartbeatAsync(List<string> args)
    {
        var info = host.Heartbeat(Agent.Id);
        var current = info == null ? new HeartbeatRule(TimeZoneId: host.TimeZone.Id) : JobPlan.From(info.Job).Heartbeat!;
        switch (args)
        {
            case [] or ["show"]:
                Json(new { enabled = info?.Job.Enabled == true, rule = current, next = info?.NextRunAt, last = info?.LastRun,
                    file = Path.Combine(host.Workspace(Agent.Id).Root, "HEARTBEAT.md") });
                return;
            case ["set", ..]:
                var target = Option(args, "--target") ?? "main";
                var zone = Option(args, "--timezone") ?? current.TimeZoneId;
                var timeout = Option(args, "--timeout");
                var enabled = Flag(args, "--enable");
                TimeOnly? Hour(string option) => Option(args, option) is { } time
                    ? TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture) : null;
                var rule = new HeartbeatRule(args.Count >= 2 ? args[1] : "",
                    Enum.Parse<HeartbeatTarget>(target, true), zone, Hour("--start"), Hour("--end"),
                    timeout == null ? 300 : int.Parse(timeout, CultureInfo.InvariantCulture));
                if (args.Count != 2) throw new ArgumentException("Supply an interval or a quoted five-field cron rule.");
                Json(host.SaveHeartbeat(Agent.Id, rule, enabled));
                return;
            case ["on" or "off"]:
                Json(host.SaveHeartbeat(Agent.Id, current, args[0] == "on"));
                return;
            case ["run"]:
                var id = info?.Job.Id ?? host.SaveHeartbeat(Agent.Id, current, false).Id;
                await host.Scheduler.RunNowAsync(id, token);
                var result = host.Scheduler.GetHistory(id)[0];
                Json(result);
                if (result.Status == JobStatus.Error) throw new InvalidOperationException(result.Error);
                return;
            case ["history"]:
                Json(info == null ? [] : host.Scheduler.GetHistory(info.Job.Id));
                return;
            default: throw new ArgumentException("See qwenpaw help for heartbeat commands.");
        }
    }

    private async Task JobsAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                Json(host.Jobs(Agent.Id));
                return;
            case ["tools", var state]:
                Store.SetSetting("scheduling-tools:" + Agent.Id, On(state) ? "1" : null);
                return;
            case ["add", var title, var expression, var zone, .. var words]:
                Json(host.SaveJob(new(agentId, title, string.Join(" ", words)),
                    JobSchedule.Cron(expression, zone == "-" ? host.TimeZone.Id : zone)));
                return;
            case ["once", var title, var timestamp, .. var words]:
                Json(host.SaveJob(new(agentId, title, string.Join(" ", words)),
                    JobSchedule.OnceInZone(timestamp, host.TimeZone.Id)));
                return;
            case ["serve"]:
                host.StartSuggestions();
                await host.Scheduler.RunAsync(token);
                return;
            case [var action, var id] when host.Jobs(Agent.Id).Any(j => j.Job.Id == id):
                switch (action)
                {
                    case "history": Json(host.Scheduler.GetHistory(id)); return;
                    case "pause": host.Scheduler.Pause(id); return;
                    case "resume": host.Scheduler.Resume(id); return;
                    case "delete": Json(host.Scheduler.Delete(id)); return;
                    case "run":
                        await host.Scheduler.RunNowAsync(id, token);
                        Json(host.Scheduler.GetHistory(id).FirstOrDefault());
                        return;
                }
                break;
        }
        throw new ArgumentException("Check the cron command and job ID.");
    }

    private async Task McpAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                Json(host.Connectors(Agent.Id));
                return;
            case ["add", var name, var uri, .. var env] when env.Length <= 1:
                if (!Uri.TryCreate(uri, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                    || url.UserInfo != "" || url.Query != "" || url.Fragment != "" || !url.IsLoopback && url.Scheme == "http")
                    throw new ArgumentException("Supply an HTTPS or loopback URL. Use an environment variable for credentials.");
                host.SaveConnector(agentId, new(name, uri, TokenVariable: env.FirstOrDefault()));
                return;
            case ["stdio", var name, var path, .. var arguments]:
                host.SaveConnector(agentId, new(name, Path.GetFullPath(path), arguments));
                return;
            case ["discover", var name, "--trust"]:
                var connector = host.Connectors(agentId).SingleOrDefault(c => c.Name == name)
                    ?? throw new ArgumentException("Unknown MCP server.");
                Json(await host.ConnectAsync(agentId, connector, token));
                return;
            case ["resources" or "prompts", _, "--trust"]:
            case ["read" or "prompt", _, _, "--trust"]:
            case ["prompt", _, _, _, "--trust"]:
                await ReadCatalogAsync(args);
                return;
            case ["remove", var name]:
                await host.RemoveConnectorAsync(agentId, name);
                return;
            default: throw new ArgumentException("See qwenpaw help for MCP.");
        }
    }

    private async Task ChannelsAsync(string[] args)
    {
        static string[] Values(string value) =>
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = args.ToList();
        var server = Option(list, "--server");
        var account = Option(list, "--bot-id");
        var port = Option(list, "--port");
        var mention = !Flag(list, "--no-mention");
        var follow = Flag(list, "--follow-threads");
        var lark = Flag(list, "--lark");
        var subscribe = Option(list, "--subscribe");
        var publish = Option(list, "--publish");
        var mqttAuth = Flag(list, "--mqtt-auth");
        var label = Option(list, "--account-label");
        var tenant = Option(list, "--tenant");
        var database = Option(list, "--messages-db");
        var sender = Option(list, "--imsg");
        var espeak = Option(list, "--espeak-ng");
        var flite = Option(list, "--flite");
        var voice = Option(list, "--speech-voice");
        ChannelSpeech? speech = (espeak, flite) switch
        {
            ({ } path, null) => new(path, SpeechBackend.EspeakNg, voice),
            (null, { } path) => new(path, SpeechBackend.FfmpegFlite, voice),
            (null, null) when voice == null => null,
            _ => throw new ArgumentException("Supply one SIP speech executable using --espeak-ng or --flite.")
        };
        switch (list)
        {
            case [] or ["list"]:
                Json(ChannelConfig.Platforms.Select(p => new { p.Id, p.Title, p.Credentials }));
                return;
            case ["show", var name]:
                Json(host.Channel(Agent.Id, name));
                return;
            case ["configure", var name, var senders, var conversations]:
                host.SaveChannel(agentId, new(name, Values(senders), Values(conversations), mention,
                    server, account, port == null ? ChannelConfig.DefaultPort(name) : int.Parse(port),
                    follow, lark, subscribe, publish, mqttAuth, label, tenant, database, sender, speech));
                return;
            case ["listen", var name]:
                await host.ListenAsync(agentId, host.Channel(agentId, name), token);
                return;
            default: throw new ArgumentException("See qwenpaw help for messaging channels.");
        }
    }
}
