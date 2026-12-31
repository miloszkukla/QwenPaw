using System.Globalization;
using QwenPaw.Advisor;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void ConfigureAdvisor(string[] args)
    {
        static string? Id(string value) => value == "default" ? null : value;
        static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);
        var current = host.Advice(agentId);
        if (args is [] or ["show"]) { Json(current); return; }
        var update = args switch
        {
            ["on" or "off"] => current with { Enabled = On(args[0]) },
            ["models", var advisor, var worker] => current with
            {
                AdvisorProviderId = Id(advisor), WorkerProviderId = Id(worker)
            },
            ["thinking", var level] => current with { AdvisorThinking = level },
            ["plan", var flag] => current with { PlanEnabled = On(flag) },
            ["followup", var flag] => current with { FollowupEnabled = On(flag) },
            ["consult", var flag] => current with { OnDemandEnabled = On(flag) },
            ["limits", var consults, var recent, var seconds] => current with
            {
                MaxConsults = Number(consults), RecentMessages = Number(recent), TimeoutSeconds = Number(seconds)
            },
            ["triggers", var consecutive, var size, var failures, var cooldown, var max] => current with
            {
                Intervention = new AdvisorIntervention(Number(consecutive), Number(size), Number(failures),
                    Number(cooldown), Number(max))
            },
            _ => throw new ArgumentException("See qwenpaw help for advisor commands.")
        };
        host.SaveAdvice(agentId, update);
        Json(host.Advice(agentId));
    }
}
