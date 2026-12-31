using System.Globalization;
using QwenPaw.Host;
using QwenPaw.Modes;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task ModesAsync(List<string> args)
    {
        if (args is [] or ["show"] or ["on" or "off"])
        {
            if (args is ["on" or "off"]) host.EnableModes(agentId, args[0] == "on");
            Print(host.ModesEnabled(agentId) ? "Optional workflows enabled." : "Optional workflows disabled.");
            return;
        }
        if (args is ["review-reset", var chatId, var workflow, var revision, var attempt])
        {
            var owner = OwnedChat(chatId);
            host.ResetMode(owner.Id, workflow, long.Parse(revision, CultureInfo.InvariantCulture), attempt);
            Print("Cleared the reviewed terminal workflow.");
            return;
        }
        var id = Option(args, "--chat");
        var provider = Option(args, "--provider");
        var command = ModeCommand.Parse(args) ??
            throw new ArgumentException("Choose autopilot, ralph, ultraqa, ultrawork or team.");
        if (command.Action == "help") { Print(PawHost.ModeHelp(command.Mode)); return; }
        if (id == null && command.Action != "start")
            throw new ArgumentException("Select the workflow conversation with --chat.");
        if (provider != null) host.Provider(provider);
        if (command.Action == "start" && !host.ModesEnabled(agentId))
            throw new InvalidOperationException("Enable optional workflows with modes on first.");
        var chat = id == null ? host.CreateChat(Agent.Id, providerId: provider) : OwnedChat(id);
        if (provider != null && chat.ProviderId != provider)
            throw new ArgumentException("Use the existing provider or start a new conversation.");
        Console.Error.WriteLine($"Chat {chat.Id}");
        if (host.ModeControl(chat, command) is { } result) { Print(result); return; }
        var run = host.StartMode(chat.Id, "/" + string.Join(" ", args), command, new(!Console.IsInputRedirected));
        await WatchRunAsync(chat, run);
    }
}
