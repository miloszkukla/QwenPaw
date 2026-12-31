using System.Globalization;
using QwenPaw.Decisions;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void Decisions(List<string> args)
    {
        if (args is [] or ["show"]) { Json(new { options = host.DecisionModel(agentId) }); return; }
        if (args is ["clear"]) { host.SaveDecisionModel(agentId, null); Print("Decision model disabled."); return; }
        if (args is ["configure", ..])
        {
            var variable = Option(args, "--key-variable");
            if (args.Count != 3) throw new ArgumentException("Supply an explicit loopback service URL and a model.");
            host.SaveDecisionModel(agentId, new DecisionOptions(args[2], args[1], variable));
        }
        else
        {
            var settings = host.DecisionModel(agentId) ?? throw new InvalidOperationException("Run decision configure first.");
            var next = args switch
            {
                ["review", var flag] => settings with { ReviewEnabled = On(flag) },
                ["compaction", var flag] => settings with { CompactionEnabled = On(flag) },
                ["timeouts", var review, var compaction] => settings with
                {
                    ReviewTimeoutSeconds = double.Parse(review, CultureInfo.InvariantCulture),
                    CompactionTimeoutSeconds = double.Parse(compaction, CultureInfo.InvariantCulture)
                },
                ["limits", var drop, var recent, var preview] => settings with
                {
                    DropThreshold = double.Parse(drop, CultureInfo.InvariantCulture),
                    PreserveRecentMessages = int.Parse(recent), PreviewChars = int.Parse(preview)
                },
                _ => throw new ArgumentException("See qwenpaw help for decision model commands.")
            };
            host.SaveDecisionModel(agentId, next);
        }
        Json(host.DecisionModel(agentId)!);
    }

    private async Task ProactiveAsync(string[] args)
    {
        if (args.Length is < 1 or > 2)
            throw new ArgumentException("Use proactive <chat-id> [on|off|status|minutes|check].");
        var chat = OwnedChat(args[0]);
        var option = args.ElementAtOrDefault(1) ?? "status";
        if (option == "check") await host.Proactive.CheckAsync(agentId, chat.Id, token);
        else if (option != "status") await host.ChatCommandAsync(chat, "/proactive " + option, token);
        Json(host.Proactive.Status(agentId, chat.Id));
    }
}
