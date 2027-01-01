using System.Globalization;
using QwenPaw.Storage;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task SessionsAsync(string[] args)
    {
        if (args is [] or ["list", ..])
        {
            var rest = args.Skip(1).ToList();
            int Number(string name, int fallback) => Option(rest, name) is { } value
                ? int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture) : fallback;
            var query = new SessionQuery(Agent.Id, Flag(rest, "--archived"), Option(rest, "--name"),
                Option(rest, "--user"), Option(rest, "--channel"), Number("--offset", 0), Number("--limit", 25),
                Flag(rest, "--created") ? SessionSort.Created : SessionSort.Updated, !Flag(rest, "--ascending"));
            if (rest.Count != 0) throw new ArgumentException("Unexpected sessions list options. See qwenpaw help.");
            Json(await Store.ListSessionsAsync(query, token));
            return;
        }

        if (args is not ["delete", .. var pairs, "--confirm"] || pairs.Length is < 2 or > 200 || pairs.Length % 2 != 0)
            throw new ArgumentException("Use sessions delete <id> <revision> [<id> <revision> ...] --confirm.");
        var reviewed = new List<SessionSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < pairs.Length; i += 2)
        {
            if (!seen.Add(pairs[i])) throw new ArgumentException("Choose each session only once.");
            var row = await Store.GetSessionAsync(Agent.Id, pairs[i], token);
            if (row == null || row.Revision != pairs[i + 1])
                throw new InvalidOperationException("The selected sessions changed. Run sessions list and review them again.");
            reviewed.Add(row);
        }
        var result = await host.DeleteSessionsAsync(Agent.Id, reviewed, token);
        Json(result);
        if (result.Any(entry => entry.CleanupIncomplete))
            throw new InvalidOperationException("Some deleted sessions have local data remaining. Review the individual outcomes.");
        if (result.Any(entry => !entry.Deleted))
            throw new InvalidOperationException("Some sessions could not be deleted. Review the individual outcomes.");
    }
}
