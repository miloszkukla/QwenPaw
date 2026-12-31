using System.Diagnostics;
using System.Globalization;
using QwenPaw.Decisions;
using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task DecisionsAsync(List<string> args)
    {
        var models = host.Models;
        if (args is [] or ["show"])
        {
            Json(new { options = host.DecisionModel(agentId), managed = new
            {
                supported = models.Piccolo.IsSupported, ready = models.IsPiccoloReady, custom = models.HasCustomPiccolo,
                downloadBytes = models.Piccolo.IsSupported ? models.Piccolo.DownloadSize : (long?)null
            } });
            return;
        }
        if (args is ["install"])
        {
            if (models.HasCustomPiccolo)
                throw new InvalidOperationException("Unset both QWENPAW_PICCOLO_SERVER and QWENPAW_PICCOLO_GGUF to install.");
            await models.Piccolo.InstallAsync(new InstallProgress(), token);
            Print("Piccolo verified. Run decision managed to select it.");
            return;
        }
        if (args is ["test"])
        {
            var timer = Stopwatch.StartNew();
            var result = await host.TestDecisionAsync(agentId, token);
            Json(new { review = result, elapsedSeconds = timer.Elapsed.TotalSeconds });
            if (result.Status != DecisionStatus.Completed || !result.RequiresApproval)
                throw new InvalidOperationException("Decision probe failed. Check the service, files and review timeout.");
            return;
        }
        if (args is ["clear"]) { host.SaveDecisionModel(agentId, null); Print("Decision model disabled."); return; }
        if (args is ["managed"]) host.SaveDecisionModel(agentId, PawHost.ManagedDecisionDefaults);
        else if (args is ["configure", ..])
        {
            var variable = Option(args, "--key-variable");
            if (args.Count != 3) throw new ArgumentException("Supply an explicit loopback service URL and a model.");
            host.SaveDecisionModel(agentId, new DecisionOptions(args[2], args[1], variable));
        }
        else
        {
            var settings = host.DecisionModel(agentId) ?? throw new InvalidOperationException("Run decision managed or configure first.");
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
