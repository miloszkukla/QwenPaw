using QwenPaw.Acp;
using QwenPaw.Coding;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void Plugins(string[] args)
    {
        var plugins = host.Plugins;
        var id = Agent.Id;
        switch (args)
        {
            case [] or ["list"]:
                Json(new { directory = plugins.PluginsDirectory, discovery = plugins.Discover(id) });
                return;
            case ["show", var name]:
                Json(plugins.Inspect(id, name));
                return;
            case ["trust", var name, var revision]:
                plugins.Trust(id, name, revision);
                break;
            case ["revoke", var name]:
                plugins.RevokeTrust(id, name);
                break;
            case ["enable", var name, var value]:
                plugins.SetEnabled(id, name, On(value));
                break;
            case ["tool", var name, var tool, var value]:
                plugins.SetToolEnabled(id, name, tool, On(value));
                break;
            case ["configure", var name, var path]:
                if (new FileInfo(path).Length > 128 * 1024) throw new InvalidDataException("Configuration exceeds 128 KiB.");
                plugins.Configure(id, name, File.ReadAllText(path));
                break;
            default: throw new ArgumentException("See qwenpaw help for plugin commands.");
        }
        Json(plugins.Inspect(id, args[1]));
    }

    private async Task AcpAsync(string[] args)
    {
        if (args is ["runners"])
        {
            Json(host.Runners(Agent.Id));
            return;
        }
        if (args is ["remove", var name])
        {
            var settings = host.Runners(Agent.Id);
            if (!settings.Runners.Any(r => r.Name == name)) throw new ArgumentException("Unknown ACP runner.");
            host.SaveRunners(Agent.Id, settings.Revision, settings.Runners.Where(r => r.Name != name).ToArray());
            return;
        }
        if (args is ["register", var runner, var work, .. var rest])
        {
            List<string> options = [.. rest];
            var variables = Option(options, "--env")?.Split(',', StringSplitOptions.TrimEntries) ?? [];
            var seconds = int.Parse(Option(options, "--timeout") ?? "300");
            if (options is not ["--", var program, .. var argv])
                throw new ArgumentException("Supply -- followed by a trusted ACP executable and any arguments.");
            var spec = new AcpRunner(runner, new(Path.GetFullPath(program), Path.GetFullPath(work), argv, variables), seconds);
            var settings = host.Runners(Agent.Id);
            host.SaveRunners(Agent.Id, settings.Revision, [.. settings.Runners.Where(r => r.Name != runner), spec]);
            Json(host.Runners(Agent.Id));
            return;
        }
        if (args is [] or ["serve"])
        {
            var server = new AcpServer(host.Runtime, Store, Agent.Id, host.Workspace(Agent.Id).Root);
            await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), token);
            return;
        }
        if (args is not ["run", var directory, var prompt, "--", var executable, .. var parameters])
            throw new ArgumentException("Choose acp serve or acp run. See qwenpaw help.");
        var launch = new AcpLaunch(Path.GetFullPath(executable), Path.GetFullPath(directory), parameters);
        await using var acp = await AcpClient.StartAsync(launch, token);
        var session = await acp.NewSessionAsync(launch.WorkingDirectory, token);
        var result = await acp.PromptAsync(session.SessionId, prompt, onUpdate: update =>
        {
            if (update.Kind == "agent_message_chunk") Console.Write(Clean(update.Text));
            if (update.Kind == "tool_call") Console.Error.WriteLine("Tool · " + Clean(update.Title));
        }, onPermission: async (permission, ct) =>
        {
            if (Console.IsInputRedirected) return null;
            var once = permission.Options.FirstOrDefault(o => o.Kind == "allow_once");
            if (once == null) return null;
            Console.Error.WriteLine($"\n{Clean(permission.Title)}\n{Clean(permission.RawInput?.GetRawText())}");
            Console.Error.Write("Allow this call once? [y/N] ");
            return await Console.In.ReadLineAsync(ct) is "y" or "Y" or "yes" ? once.OptionId : null;
        }, cancellationToken: token);
        Console.WriteLine();
        Console.Error.WriteLine("ACP · " + Clean(result.StopReason));
    }

    private async Task CodingAsync(List<string> args)
    {
        var chat = Option(args, "--chat");
        if (chat != null && host.Chat(chat).AgentId != Agent.Id)
            throw new ArgumentException("Select the agent that owns this chat.");
        var projects = new ProjectSelection(host.Workspace(Agent.Id).Root);
        switch (args)
        {
            case ["select", var path]:
                projects.Select(Path.GetFullPath(path), chatId: chat);
                break;
            case ["clear"]:
                projects.Clear(chat);
                break;
            case ["enable", var value]:
                projects.SetEnabled(On(value));
                break;
            case [] or ["projects"]: break;
            default:
                if (!projects.Get(chat).Enabled) throw new InvalidOperationException("Run coding enable on first.");
                await GitAsync(projects.Open(chat), args.ToArray());
                return;
        }
        Json(projects.Get(chat));
    }

    private async Task GitAsync(GitProject git, string[] args)
    {
        switch (args)
        {
            case ["status"]: break;
            case ["branches"]: Json(await git.BranchesAsync(token)); return;
            case ["history"]: Json(await git.HistoryAsync(cancellationToken: token)); return;
            case ["worktrees"]: Json(await git.ListForksAsync(token)); return;
            case ["fork", .. var names] when names.Length <= 1:
                Json(await git.ForkAsync(names.FirstOrDefault(), token));
                return;
            case ["show", var commit]:
                Print(await git.CommitDiffAsync(commit, token));
                return;
            case ["diff", .. var options]:
                var remaining = options.ToList();
                bool staged = remaining.Remove("--staged");
                bool untracked = remaining.Remove("--untracked");
                if (remaining.Count > 1 || staged && untracked) throw new ArgumentException("Choose one file and one diff type.");
                Print(await git.DiffAsync(remaining.FirstOrDefault(), staged, untracked, token));
                return;
            case ["init"]: await git.InitializeAsync(token); break;
            case ["stage", .. var paths]: await git.StageAsync(paths, token); break;
            case ["unstage", .. var paths]: await git.UnstageAsync(paths, token); break;
            case ["commit", .. var words]:
                Json(await git.CommitAsync(string.Join(' ', words), token));
                return;
            case ["checkout", var branch]: await git.CheckoutAsync(branch, false, token); break;
            case ["checkout", var branch, "--create"]: await git.CheckoutAsync(branch, true, token); break;
            default: throw new ArgumentException("See qwenpaw help for Git commands.");
        }
        Json(await git.StatusAsync(token));
    }
}
