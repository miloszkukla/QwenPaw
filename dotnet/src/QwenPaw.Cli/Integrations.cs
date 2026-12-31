using System.Globalization;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.Cli;

public sealed partial class Program
{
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
                Json(host.SaveJob(new(agentId, title, string.Join(" ", words)), JobSchedule.Cron(expression, zone)));
                return;
            case ["once", var title, var timestamp, .. var words]:
                Json(host.SaveJob(new(agentId, title, string.Join(" ", words)),
                    JobSchedule.Once(DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture))));
                return;
            case ["serve"]:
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
                    server, account, port == null ? 6199 : int.Parse(port), follow));
                return;
            case ["listen", var name]:
                await host.ListenAsync(agentId, host.Channel(agentId, name), token);
                return;
            default: throw new ArgumentException("See qwenpaw help for messaging channels.");
        }
    }
}
