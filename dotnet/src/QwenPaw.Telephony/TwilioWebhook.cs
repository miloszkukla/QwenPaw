using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace QwenPaw.Telephony;

internal sealed class TwilioWebhook
{
    private readonly string _https;
    private readonly string _wss;
    private readonly byte[] _secret;

    internal TwilioWebhook(Uri publicBaseUri, string authToken)
    {
        TwilioVoiceChannel.ValidatePublicBaseUri(publicBaseUri);
        _https = publicBaseUri.AbsoluteUri.TrimEnd('/');
        _wss = "wss" + _https[Uri.UriSchemeHttps.Length..];
        _secret = Encoding.UTF8.GetBytes(authToken);
    }

    internal string Twiml(string token)
    {
        var relay = new XElement("ConversationRelay",
            new XAttribute("url", $"{_wss}/voice/ws?token={token}"),
            new XAttribute("welcomeGreeting", "Hi! This is QwenPaw. How can I help you?"),
            new XAttribute("ttsProvider", "google"),
            new XAttribute("voice", "en-US-Journey-D"),
            new XAttribute("transcriptionProvider", "deepgram"),
            new XAttribute("language", "en-US"),
            new XAttribute("interruptible", "true"));
        return new XElement("Response", new XElement("Connect", relay)).ToString(SaveOptions.DisableFormatting);
    }

    internal async Task<SortedDictionary<string, string>?> SignedFormAsync(HttpRequest request, CancellationToken ct)
    {
        if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded",
                StringComparison.OrdinalIgnoreCase) || request.ContentLength > 65536 ||
            request.Headers["X-Twilio-Signature"].Count != 1)
            return null;

        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var reader = new FormReader(request.Body) { KeyLengthLimit = 128, ValueLengthLimit = 4096 };
        try
        {
            while (await reader.ReadNextPairAsync(ct) is { } pair)
            {
                if (fields.Count >= 128 || pair.Key.Length == 0 || !fields.TryAdd(pair.Key, pair.Value))
                    return null;
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }

        // Twilio signs the original query verbatim and the decoded form in ordinal key order.
        var payload = new StringBuilder(_https).Append(request.Path.Value).Append(request.QueryString.Value);
        foreach (var (key, value) in fields)
            payload.Append(key).Append(value);
        return Valid(request, payload.ToString()) ? fields : null;
    }

    internal bool SignedUpgrade(HttpRequest request)
    {
        var suffix = "/voice/ws" + request.QueryString.Value;
        return Valid(request, _https + suffix) || Valid(request, _wss + suffix);
    }

    private bool Valid(HttpRequest request, string payload)
    {
        var header = request.Headers["X-Twilio-Signature"];
        if (header.Count != 1 || header[0] is not { Length: 28 } signature)
            return false;
        // The Twilio X-Twilio-Signature wire format specifies HMAC-SHA1 and standard Base64.
        byte[] mac = HMACSHA1.HashData(_secret, Encoding.UTF8.GetBytes(payload));
        byte[] expected = Encoding.ASCII.GetBytes(Convert.ToBase64String(mac));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signature));
    }
}
