using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static QwenPaw.Telephony.AzureJson;

namespace QwenPaw.Telephony;

internal static class AzureJson
{
    internal static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };
    internal static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;
    internal static string? Text(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;
}

/// <summary>Connector trust is rooted at the fixed Microsoft metadata URL, never at a JWT supplied URL.</summary>
internal sealed class AzureConnector(string appId, string password, string tenant, HttpClient http, TimeProvider clock)
{
    private const string Metadata = "https://login.botframework.com/v1/.well-known/openidconfiguration";
    private const string Issuer = "https://api.botframework.com";
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Dictionary<string, JsonElement> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset _fetched, _expires;
    private string? _token;

    internal sealed record Identity(JsonElement Claims, JsonElement Endorsements)
    {
        internal bool Matches(string serviceUrl, string channel)
        {
            bool bound = false;
            foreach (string name in new[] { "serviceurl", "serviceUrl" })
            {
                if (!Claims.TryGetProperty(name, out var claim)) continue;
                if (claim.ValueKind != JsonValueKind.String || claim.GetString() != serviceUrl) return false;
                bound = true;
            }
            return bound && (Endorsements.ValueKind == JsonValueKind.Undefined ||
                Endorsements.ValueKind == JsonValueKind.Array &&
                Endorsements.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
                    item.GetString() == channel));
        }
    }

    private static byte[] Decode(string value)
    {
        byte[] bytes = Base64Url.DecodeFromChars(value);
        if (value.Length == 0 || Base64Url.EncodeToString(bytes) != value)
            throw new FormatException("Invalid JWT encoding.");
        return bytes;
    }

    private static JsonElement DecodeObject(string encoded)
    {
        using var document = JsonDocument.Parse(Decode(encoded), Options);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("Invalid JWT object.");
        return document.RootElement.Clone();
    }

    internal async Task<Identity?> AuthenticateAsync(string? authorization, CancellationToken ct)
    {
        if (authorization is not { Length: > 7 and <= 16384 } ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            string[] parts = authorization[7..].Split('.');
            if (parts.Length != 3) return null;
            var header = DecodeObject(parts[0]);
            string? kid = Text(header, "kid");
            if (Text(header, "alg") != "RS256" || string.IsNullOrWhiteSpace(kid) || kid.Length > 256 ||
                header.TryGetProperty("crit", out _) || header.TryGetProperty("b64", out _)) return null;

            var key = await KeyAsync(kid, ct);
            if (Text(key, "kty") != "RSA" || Text(key, "n") is not { } modulus || Text(key, "e") is not { } exponent ||
                key.TryGetProperty("alg", out _) && Text(key, "alg") != "RS256" ||
                key.TryGetProperty("use", out _) && Text(key, "use") != "sig") return null;
            byte[] n = Decode(modulus), e = Decode(exponent);
            if (n.Length is < 256 or > 1024 || e.Length > 8) return null;
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = n, Exponent = e });
            if (rsa.KeySize < 2048 || !rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return null;

            var claims = DecodeObject(parts[1]);
            long now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (Text(claims, "iss") is not (Issuer or "https://sts.windows.net/d6d49420-f39b-4df7-a1dc-d59a935871db/" or
                "https://login.microsoftonline.com/d6d49420-f39b-4df7-a1dc-d59a935871db/v2.0") ||
                Text(claims, "aud") != appId ||
                !Field(claims, "nbf").TryGetInt64(out long start) || start > now + 300 ||
                !Field(claims, "exp").TryGetInt64(out long end) || end <= now - 300 || end <= start ||
                claims.TryGetProperty("iat", out var issued) && (!issued.TryGetInt64(out long iat) || iat > now + 300))
                return null;
            return new(claims, Field(key, "endorsements"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or CryptographicException or
            InvalidOperationException or ArgumentException or FormatException or IOException)
        {
            return null;
        }
    }

    private async Task<JsonElement> KeyAsync(string kid, CancellationToken ct)
    {
        await _keyLock.WaitAsync(ct);
        try
        {
            var age = clock.GetUtcNow() - _fetched;
            if (age >= TimeSpan.FromHours(1) || !_keys.ContainsKey(kid) && age >= TimeSpan.FromMinutes(1))
            {
                using var discover = new HttpRequestMessage(HttpMethod.Get, Metadata);
                var metadata = await RequestAsync(discover, ct);
                if (Text(metadata, "issuer") != Issuer ||
                    !Uri.TryCreate(Text(metadata, "jwks_uri"), UriKind.Absolute, out var uri) ||
                    uri.Scheme != "https" || uri.IdnHost != "login.botframework.com" || uri.Port != 443 ||
                    uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                    return default;
                using var fetch = new HttpRequestMessage(HttpMethod.Get, uri);
                var set = Field(await RequestAsync(fetch, ct), "keys");
                if (set.ValueKind != JsonValueKind.Array) return default;
                var keys = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var key in set.EnumerateArray())
                {
                    if (Text(key, "kid") is not { Length: > 0 } id || !keys.TryAdd(id, key)) return default;
                }
                _keys.Clear();
                foreach (var key in keys) _keys.Add(key.Key, key.Value);
                _fetched = clock.GetUtcNow();
            }
            return _keys.GetValueOrDefault(kid);
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token != null && _expires > clock.GetUtcNow().AddSeconds(60)) return _token;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = appId,
                    ["client_secret"] = password,
                    ["scope"] = Issuer + "/.default"
                })
            };
            var result = await RequestAsync(request, ct);
            string? value = Text(result, "access_token");
            if (string.IsNullOrWhiteSpace(value) || value.Any(c => c <= 32 || c >= 127) ||
                !Field(result, "expires_in").TryGetInt32(out int seconds) || seconds <= 0)
                throw new InvalidDataException("Invalid Azure Bot OAuth response.");
            _expires = clock.GetUtcNow().AddSeconds(Math.Min(seconds, 86400));
            return _token = value;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    internal async Task<string> ReplyAsync(Uri url, string recipient, string text, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { type = "message", from = new { id = recipient }, text })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        var response = await RequestAsync(request, ct);
        return Text(response, "id") is { Length: > 0 } receipt ? receipt : "";
    }

    private async Task<JsonElement> RequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("Azure Bot transport failed. Delivery status is unknown.");
        }
        using (response)
        {
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted))
                throw new HttpRequestException("Azure Bot request rejected.", null, response.StatusCode);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0) return default;
            using var body = JsonDocument.Parse(bytes, Options);
            return body.RootElement.Clone();
        }
    }
}
