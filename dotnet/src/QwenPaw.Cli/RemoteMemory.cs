using System.Globalization;
using QwenPaw.RemoteMemory;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task RemoteMemoryAsync(List<string> args)
    {
        if (args is ["configure", ..])
        {
            var key = Option(args, "--key-variable") ?? throw new ArgumentException("Supply --key-variable NAME.");
            var timeout = double.Parse(Option(args, "--timeout") ?? "10", CultureInfo.InvariantCulture);
            var results = int.Parse(Option(args, "--results") ?? "3");
            var bytes = int.Parse(Option(args, "--bytes") ?? "12000");
            var isolation = On(Option(args, "--isolation") ?? "on");
            var tokens = Option(args, "--tokens");
            var commit = Option(args, "--commit");
            if (args is not ["configure", "adbpg" or "openviking", _])
                throw new ArgumentException("Choose adbpg or openviking and supply a server URL.");
            var backend = args[1] == "adbpg" ? RemoteMemoryBackend.Adbpg : RemoteMemoryBackend.OpenViking;
            if (backend == RemoteMemoryBackend.Adbpg && (tokens != null || commit != null))
                throw new ArgumentException("Only OpenViking uses --tokens or --commit.");
            var policy = commit switch
            {
                null or "auto" => OpenVikingCommitPolicy.Auto,
                "every-turn" => OpenVikingCommitPolicy.EveryTurn,
                _ => throw new ArgumentException("Choose --commit auto or every-turn.")
            };
            host.SaveRemoteMemory(agentId, new(new(backend, args[2], timeout, MaxResults: results, MaxContextBytes: bytes,
                MemoryIsolation: isolation, RetrievalTokenBudget: int.Parse(tokens ?? "2048"), CommitPolicy: policy), key));
        }
        else if (args is ["clear"]) host.SaveRemoteMemory(agentId, null);
        else if (args is ["test"])
        {
            Json(new { scope = await host.ProbeRemoteMemoryAsync(agentId, token) });
            return;
        }
        else if (args is ["recall" or "persist", var flag])
        {
            var current = host.RemoteMemory(agentId) ?? throw new InvalidOperationException("Configure ADBPG or OpenViking first.");
            var next = args[0] == "recall" ? current.Options with { AutoRecall = On(flag) }
                : current.Options with { AutoPersist = On(flag) };
            host.SaveRemoteMemory(agentId, current with { Options = next });
        }
        else if (args is not ([] or ["show"])) throw new ArgumentException("See qwenpaw help for memory backend.");
        Json(new { settings = host.RemoteMemory(agentId), lastError = host.RemoteMemoryError(agentId) });
    }
}
