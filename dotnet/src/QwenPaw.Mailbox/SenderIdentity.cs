using MimeKit;
using MimeKit.Cryptography;

namespace QwenPaw.Mailbox;

internal static class SenderIdentity
{
    internal static string? Verified(MailProvider provider, MimeMessage message)
    {
        var from = message.From.Mailboxes.Take(2).ToArray();
        if (from.Length != 1 || !Valid(from[0]))
            return null;
        var received = message.Headers.FirstOrDefault(h => h.Id == HeaderId.Received);
        if (received == null || !Received.TryParse(received.RawValue, out var traceHeader) ||
            traceHeader?.By is not { Length: > 0 } deliveredBy ||
            traceHeader.Clauses.Count(c => c.Id == ReceivedClauseId.By) != 1)
            return null;
        string receiver = deliveredBy.TrimEnd('.');

        var results = message.Headers.Where(h => h.Id == HeaderId.AuthenticationResults);
        bool coremail = provider.Domain is "163.com" or "126.com" or "yeah.net";
        if (coremail)
        {
            string? transaction = traceHeader.Id;
            var trace = message.Headers.LastOrDefault(h => h.Field.Equals("X-CM-TRANSID", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(transaction) || transaction != trace?.Value.Trim())
                return null;
        }
        var result = coremail ? results.LastOrDefault() : results.FirstOrDefault();
        if (result == null || !AuthenticationResults.TryParse(result.RawValue, out var auth) ||
            auth?.AuthenticationServiceIdentifier is not { Length: > 0 } service)
            return null;
        string host = service.TrimEnd('.');
        string[] domains = provider.Domain switch
        {
            "gmail.com" => ["google.com", "gmail.com"],
            "foxmail.com" => ["qq.com"],
            "sina.cn" => ["sina.cn", "sina.com"],
            "126.com" or "yeah.net" => [provider.Domain, "163.com"],
            _ => [provider.Domain]
        };
        bool trusted = coremail && host.Equals(receiver, StringComparison.OrdinalIgnoreCase) ||
            domains.Any(domain => Matches(host, domain) && Matches(receiver, domain));
        if (!trusted)
            return null;

        string? envelope = null;
        foreach (var method in auth.Results)
        {
            if (!string.Equals(method.Result, "pass", StringComparison.OrdinalIgnoreCase))
                continue;
            string? Field(string key) => method.Properties.FirstOrDefault(p =>
                $"{p.PropertyType}.{p.Property}".Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
            switch (method.Method.ToLowerInvariant())
            {
                case "dmarc" when Field("header.from") is { } domain:
                    if (Matches(from[0].Domain, domain))
                        return from[0].Address;
                    break;
                case "dkim" when (Field("header.d") ?? Field("header.i")) is { } signing:
                    if (Matches(from[0].Domain, signing[(signing.LastIndexOf('@') + 1)..]))
                        return from[0].Address;
                    break;
                case "spf" when Field("smtp.mailfrom") is { } returnPath:
                    if (MailboxAddress.TryParse(returnPath, out var sender) && Valid(sender))
                        envelope = sender.Address;
                    break;
            }
        }
        return envelope;
    }

    private static bool Matches(string host, string domain) =>
        domain.Contains('.') && Uri.CheckHostName(domain) == UriHostNameType.Dns &&
        (host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    private static bool Valid(MailboxAddress sender) =>
        sender.Address.Length <= 254 && sender.Address.Count(c => c == '@') == 1 &&
        !sender.Address.Any(c => c == '*' || char.IsControl(c) || char.IsWhiteSpace(c)) &&
        sender.Domain.Contains('.') && Uri.CheckHostName(sender.Domain) == UriHostNameType.Dns &&
        !sender.Domain.Equals("invalid.local", StringComparison.OrdinalIgnoreCase);
}
