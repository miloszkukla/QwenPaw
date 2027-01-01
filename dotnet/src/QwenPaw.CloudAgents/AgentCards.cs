using System.Text;
using System.Text.Json;

namespace QwenPaw.CloudAgents;

public sealed partial class CloudAgentClient
{
    private const string Hub = "https://agenthub.cn-beijing.aliyuncs.com/agents?maxResults=10";

    /// <summary>A passive snapshot, including unexpired anonymous discovery results.</summary>
    public IReadOnlyList<CloudAgentInfo> List()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _clock.GetUtcNow();
            return _agents.Values.Select(a => _cards.TryGetValue(a.Alias, out var saved) && saved.ExpiresAt > now
                ? saved.Card : Empty(a, "not_connected")).ToArray();
        }
    }

    private static CloudAgentInfo Empty(CloudAgent agent, string status) =>
        new(agent.Alias, agent.Url, agent.Auth, status, "", "", "", [], [], new(false, false));

    public Task<CloudAgentInfo> DiscoverAsync(string alias, CancellationToken cancellationToken = default)
    {
        var agent = Resolve(alias);
        return BoundedAsync(Math.Min(agent.TimeoutSeconds, 30), ct => CardAsync(agent, true, ct), cancellationToken);
    }

    private async Task<CloudAgentInfo> CardAsync(CloudAgent agent, bool refresh, CancellationToken token)
    {
        lock (_gate)
        {
            if (!refresh && _cards.TryGetValue(agent.Alias, out var cached) &&
                cached.ExpiresAt > _clock.GetUtcNow() && cached.Card.Status == "connected")
                return cached.Card;
            _cards.Remove(agent.Alias);
        }
        try
        {
            var json = await CloudWire.GetAsync(_discovery, agent.DiscoveryUrl, token).ConfigureAwait(false);
            var info = Describe(agent, json, "connected");
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _cards[agent.Alias] = new(info, _clock.GetUtcNow().AddHours(1));
            }
            return info;
        }
        catch
        {
            lock (_gate)
                if (!_disposed && !token.IsCancellationRequested)
                    _cards[agent.Alias] = new(Empty(agent, "error"), _clock.GetUtcNow().AddMinutes(1));
            throw;
        }
    }

    /// <summary>Fetch the public catalogue only. Results never grant access or register destinations.</summary>
    public Task<IReadOnlyList<CloudAgentInfo>> BrowseHubAsync(CancellationToken cancellationToken = default) =>
        BoundedAsync<IReadOnlyList<CloudAgentInfo>>(30, CatalogueAsync, cancellationToken);

    private async Task<IReadOnlyList<CloudAgentInfo>> CatalogueAsync(CancellationToken token)
    {
        var results = new List<CloudAgentInfo>();
        var aliases = new HashSet<string>(_agents.Keys, StringComparer.OrdinalIgnoreCase);
        var urls = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string cursor = "";
        for (int page = 0; page < 32; page++)
        {
            string url = cursor == "" ? Hub : Hub + "&nextToken=" + Uri.EscapeDataString(cursor);
            var response = await CloudWire.GetAsync(_discovery, url, token, a2a: false).ConfigureAwait(false);
            if (response.Field("results").ValueKind != JsonValueKind.Array)
                throw CloudAgentException.Invalid();
            foreach (var item in response.Items("results", 10))
            {
                try
                {
                    var endpoint = item.Items("supportedInterfaces", 16).FirstOrDefault().Text("url");
                    if (endpoint == "") continue;
                    string normalized = CloudAgent.GatewayBase(endpoint);
                    if (urls.Contains(normalized)) continue;
                    string root = SuggestAlias(item.Text("name", 256));
                    string alias = root;
                    for (int suffix = 2; aliases.Contains(alias); suffix++)
                        alias = root + "-" + suffix;
                    results.Add(Describe(new(alias, normalized, CloudAuth.Gateway), item, "candidate"));
                    urls.Add(normalized);
                    aliases.Add(alias);
                }
                catch (Exception ex) when (ex is ArgumentException or CloudAgentException)
                {
                    // Ignore malformed candidates without following their URLs or reserving their aliases.
                }
            }
            cursor = response.Text("nextToken", 1024);
            if (cursor == "") return results;
            if (cursor.Any(char.IsControl) || !seen.Add(cursor))
                throw CloudAgentException.Invalid();
        }
        throw CloudAgentException.Limit();
    }

    private static string SuggestAlias(string name)
    {
        var alias = new StringBuilder();
        bool gap = false;
        foreach (char c in name)
        {
            if (alias.Length >= 56) break;
            if (!char.IsLetterOrDigit(c))
            {
                gap = true;
                continue;
            }
            if (gap && alias.Length > 0) alias.Append('-');
            alias.Append(char.ToLowerInvariant(c));
            gap = false;
        }
        return alias.Length > 0 ? alias.ToString() : "agent";
    }

    private static CloudAgentInfo Describe(CloudAgent agent, JsonElement card, string status)
    {
        string name = Clean(card.Text("name", 256));
        if (name == "" && status == "connected")
            throw CloudAgentException.Invalid();
        string advertised = card.Text("url");
        if (status == "connected" && advertised != "" && !Matches(agent, advertised))
            throw new CloudAgentException("Agent card requested an unapproved destination. Check the owner registration.");

        var interfaces = new List<CloudInterface>();
        foreach (var entry in card.Items("supportedInterfaces", 16).Concat(card.Items("additionalInterfaces", 16)))
        {
            string url = entry.Text("url");
            if (!Matches(agent, url)) continue;
            string protocol = entry.Text("protocolBinding", 64);
            if (protocol == "") protocol = entry.Text("preferredTransport", 64);
            interfaces.Add(new(url, Clean(protocol), Clean(entry.Text("protocolVersion", 64))));
        }
        if (status == "connected" && advertised == "" && interfaces.Count == 0 &&
            (card.Items("supportedInterfaces", 16).Any() || card.Items("additionalInterfaces", 16).Any()))
            throw new CloudAgentException("No offered interface matches the owner registration.");

        var skills = card.Items("skills", 64).Select(s =>
            new CloudSkill(Clean(s.Text("name", 128)), Clean(s.Text("description", 1024)))).ToList().AsReadOnly();
        var caps = card.Field("capabilities");
        return new(agent.Alias, agent.Url, agent.Auth, status, name == "" ? agent.Alias : name,
            Clean(card.Text("description", 2048)), Clean(card.Text("version", 64)), skills, interfaces.AsReadOnly(),
            new(caps.Flag("streaming"), caps.Flag("pushNotifications") ||
                caps.Field("pushNotificationConfig").ValueKind is JsonValueKind.True or JsonValueKind.Object));
    }

    private static bool Matches(CloudAgent agent, string advertised)
    {
        try
        {
            string url = CloudAgent.Endpoint(advertised, agent.Auth == CloudAuth.Gateway);
            return url == agent.Url || url == agent.RpcUrl;
        }
        catch (ArgumentException) { return false; }
    }

    private static string Clean(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}