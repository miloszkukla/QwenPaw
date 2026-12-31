using System.Net;

namespace QwenPaw.PowerContext;

public sealed record PowerContextOptions(
    string BaseUrl, string ScopeId = "", double Timeout = 10, bool AutoRecall = false,
    bool AutoPersist = false, int MaxResults = 3, int MaxContextBytes = 12000)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Length > 2048 ||
            BaseUrl.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '?' or '#' or '\\' or '@') ||
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) || !address.IsWellFormedOriginalString() ||
            string.IsNullOrEmpty(address.Host) || address.Port == 0 || !string.IsNullOrEmpty(address.UserInfo) ||
            !(address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp && IsLoopback(address)))
            throw new ArgumentException("Choose an HTTPS server or a local loopback HTTP server without credentials, query or fragment.");
        if (ScopeId is null || ScopeId.Length > 256 || ScopeId.Any(char.IsControl) ||
            ScopeId.Length != 0 && string.IsNullOrWhiteSpace(ScopeId))
            throw new ArgumentException("Choose a scope of at most 256 characters or leave it empty for agent isolation.");
        if (!double.IsFinite(Timeout) || Timeout is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Choose a timeout from 1 to 60 seconds.");
        if (MaxResults is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(MaxResults), "Choose 1 to 50 results.");
        if (MaxContextBytes is < 1024 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(MaxContextBytes), "Choose a context budget of 1024 to 32768 bytes.");
    }

    private static bool IsLoopback(Uri address) =>
        address.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(address.IdnHost, out var ip) && IPAddress.IsLoopback(ip);
}
