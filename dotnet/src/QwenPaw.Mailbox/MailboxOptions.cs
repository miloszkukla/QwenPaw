using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using MimeKit;

[assembly: InternalsVisibleTo("QwenPaw.Mailbox.Tests")]

namespace QwenPaw.Mailbox;

/// <summary>One trusted host configuration for one agent. The secret itself is resolved at execution time.</summary>
public sealed record MailboxOptions(string Address, string CredentialVariable, string StateDirectory,
    bool AccessControlEnabled = true, int TimeoutSeconds = 45);

public sealed record MailProvider(string Domain, string ImapHost, string SmtpHost, bool Identify,
    bool SupportsTextSearch, bool SupportsSenderSearch, bool SupportsCopy)
{
    public const int ImapPort = 993;
    public const int SmtpPort = 465;

    public static MailProvider ForAddress(string address)
    {
        if (!MailboxAddress.TryParse(address, out var mailbox) || mailbox.Address != address ||
            address.Length > 254 || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            address.Contains('*') || address.Count(c => c == '@') != 1)
            throw new ArgumentException("Choose a single personal mailbox address.", nameof(address));

        string domain = mailbox.Domain.ToLowerInvariant();
        bool restricted = domain is "163.com" or "126.com" or "yeah.net" or "sina.com" or "sina.cn";
        if (!restricted && domain is not ("gmail.com" or "qq.com" or "foxmail.com" or "aliyun.com"))
            throw new ArgumentException("This personal mailbox domain is unsupported.", nameof(address));
        string suffix = domain == "foxmail.com" ? "qq.com" : domain;
        return new(domain, "imap." + suffix, "smtp." + suffix,
            suffix is "163.com" or "126.com" or "yeah.net" or "qq.com",
            !restricted && suffix != "aliyun.com", !restricted, !restricted);
    }

    internal static string StatePath(MailboxOptions options)
    {
        if (string.IsNullOrEmpty(options.CredentialVariable) || options.CredentialVariable.Length > 256 ||
            options.CredentialVariable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new ArgumentException("Specify a credential variable name.");
        if (!Path.IsPathFullyQualified(options.StateDirectory))
            throw new ArgumentException("Choose a private absolute mailbox state directory.");
        if (options.TimeoutSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(options), "Choose a timeout from 1 to 300 seconds.");
        var bytes = Encoding.UTF8.GetBytes(options.Address.ToLowerInvariant());
        return Path.Combine(options.StateDirectory, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    internal static object Registration(string domain, string? username)
    {
        bool netease = domain is "163.com" or "126.com" or "yeah.net";
        if (!netease && domain is not ("qq.com" or "foxmail.com"))
            throw new MailboxException("Registration guidance is available for NetEase and QQ personal accounts only.");
        const string letters = "abcdefghijklmnopqrstuvwxyz";
        username ??= RandomNumberGenerator.GetString(letters, 1)
            + RandomNumberGenerator.GetString(letters + "0123456789", 9);
        if (username.Length < (netease ? 6 : 5) || username.Length > 18 || !char.IsAsciiLetter(username[0]) ||
            username.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != (netease ? '_' : '-')))
            throw new MailboxException("Choose a valid personal account name starting with a letter.");
        return new
        {
            domain, username,
            alternatives = new[] { "01", "88", "66" }.Select(s => username[..Math.Min(username.Length, 16)] + s),
            registration_url = netease ? "https://zc.reg.163.com/regInitialized" : "https://ssl.zc.qq.com/v3/index-chs.html",
            next_action = "Register on the provider site. Complete verification privately. Enable IMAP and SMTP and configure the host credential variable."
        };
    }
}

public sealed class MailboxException(string message) : Exception(message)
{
    internal bool Retryable { get; init; }
}
