using System.Globalization;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task PowerContextAsync(List<string> args)
    {
        if (args is ["configure", ..])
        {
            var key = Option(args, "--key-variable");
            var scope = Option(args, "--scope") ?? "";
            var timeout = double.Parse(Option(args, "--timeout") ?? "10", CultureInfo.InvariantCulture);
            var results = int.Parse(Option(args, "--results") ?? "3");
            var bytes = int.Parse(Option(args, "--bytes") ?? "12000");
            if (args.Count != 2) throw new ArgumentException("Supply one PowerContext URL and named settings.");
            host.SavePowerContext(agentId, new(new(args[1], scope, timeout, MaxResults: results, MaxContextBytes: bytes), key));
        }
        else if (args is ["clear"]) host.SavePowerContext(agentId, null);
        else if (args is ["test"])
        {
            Json(new { scope = await host.ProbePowerContextAsync(agentId, token) });
            return;
        }
        else if (args is ["recall" or "persist", var flag])
        {
            var current = host.PowerContext(agentId) ?? throw new InvalidOperationException("Configure PowerContext first.");
            var next = args[0] == "recall" ? current.Options with { AutoRecall = On(flag) }
                : current.Options with { AutoPersist = On(flag) };
            host.SavePowerContext(agentId, current with { Options = next });
        }
        else if (args is not ([] or ["show"])) throw new ArgumentException("See qwenpaw help for PowerContext.");
        Json(new { settings = host.PowerContext(agentId), lastError = host.PowerContextError(agentId) });
    }
}
