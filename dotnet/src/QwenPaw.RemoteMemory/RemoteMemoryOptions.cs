using System.Net;

namespace QwenPaw.RemoteMemory;

public enum RemoteMemoryBackend { Adbpg, OpenViking }
public enum OpenVikingCommitPolicy { Auto, EveryTurn }

public sealed record RemoteMemoryOptions(
    RemoteMemoryBackend Backend, string BaseUrl, double Timeout = 10, bool AutoRecall = false,
    bool AutoPersist = false, int MaxResults = 3, int MaxContextBytes = 12000, bool MemoryIsolation = true,
    int RetrievalTokenBudget = 2048, OpenVikingCommitPolicy CommitPolicy = OpenVikingCommitPolicy.Auto)
{
    internal string Label => Backend == RemoteMemoryBackend.Adbpg ? "ADBPG" : "OpenViking";
    internal Uri Endpoint => new(BaseUrl.TrimEnd('/') + "/");

    public void Validate()
    {
        if (!Enum.IsDefined(Backend) || !Enum.IsDefined(CommitPolicy))
            throw new ArgumentException("Choose a supported remote memory backend and commit policy.");
        if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Length > 2048 ||
            BaseUrl.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '?' or '#' or '\\' or '@') ||
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsWellFormedOriginalString() ||
            string.IsNullOrEmpty(endpoint.Host) || endpoint.Port == 0 || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !(endpoint.Scheme == Uri.UriSchemeHttps || endpoint.Scheme == Uri.UriSchemeHttp && IsLoopback(endpoint)))
            throw new ArgumentException("Choose an HTTPS server or loopback HTTP server without credentials, query or fragment.");
        if (!double.IsFinite(Timeout) || Timeout is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Choose a timeout from 1 to 300 seconds.");
        if (MaxResults is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(MaxResults), "Choose 1 to 20 results.");
        if (MaxContextBytes is < 1024 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(MaxContextBytes), "Choose a budget of 1024 to 32768 bytes.");
        if (RetrievalTokenBudget is < 64 or > 32000)
            throw new ArgumentOutOfRangeException(nameof(RetrievalTokenBudget), "Choose 64 to 32000 retrieval tokens.");
        if (Backend == RemoteMemoryBackend.Adbpg && CommitPolicy != OpenVikingCommitPolicy.Auto)
            throw new ArgumentException("Explicit commits are available only on OpenViking.");
    }

    private static bool IsLoopback(Uri address) =>
        address.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(address.IdnHost, out var ip) && IPAddress.IsLoopback(ip);
}
