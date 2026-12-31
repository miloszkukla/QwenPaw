using System.Runtime.CompilerServices;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit.Text;

namespace QwenPaw.Mailbox;

public sealed partial class MailboxService
{
    /// <summary>Opt-in host feed. The first call baselines the inbox. Only accepted deliveries are returned.</summary>
    public async Task<IReadOnlyList<MailNotice>> PollAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            using var client = await _transport.OpenAsync(timeout.Token).ConfigureAwait(false);
            var folder = await OpenFolderAsync(client, "INBOX", null, false, timeout.Token).ConfigureAwait(false);
            await CollectAsync(folder, timeout.Token).ConfigureAwait(false);
            return Access.Approved;
        }
        catch (MailboxException) { throw; }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new MailboxException(timeout.IsCancellationRequested
                ? "The mailbox poll timed out." : "The inbox could not be checked.")
            {
                Retryable = timeout.IsCancellationRequested || ex is IOException or System.Net.Sockets.SocketException or TimeoutException
            };
        }
    }

    private async Task CollectAsync(IMailFolder folder, CancellationToken token)
    {
        var (validity, last) = Access.Cursor();
        if (validity != folder.UidValidity)
        {
            uint baseline = 0;
            if (folder.Count > 0)
            {
                if (folder.UidNext is { IsValid: true } next)
                    baseline = next.Id - 1;
                else
                {
                    var newest = await folder.FetchAsync(folder.Count - 1, -1,
                        new FetchRequest(MessageSummaryItems.UniqueId), token).ConfigureAwait(false);
                    baseline = newest.Max(m => m.UniqueId.Id);
                }
            }
            Access.Reset(folder.UidValidity, baseline, validity);
            return;
        }

        if (folder.Count == 0 || last == uint.MaxValue || folder.UidNext is { } high && high.Id <= last + 1)
            return;
        var range = new UniqueIdRange(new UniqueId(last + 1), UniqueId.MaxValue);
        var ids = await folder.SearchAsync(SearchQuery.Uids(range), token).ConfigureAwait(false);
        var incoming = new List<MailNotice>();
        foreach (var id in ids.Where(id => id.Id > last).OrderBy(id => id.Id).Take(50))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var message = await ReadMessageAsync(folder, id.Id, token, preview: true).ConfigureAwait(false);
                var from = message.From.Mailboxes.FirstOrDefault();
                var verified = SenderIdentity.Verified(_provider, message);
                string? preview = message.TextBody;
                if (string.IsNullOrWhiteSpace(preview) && message.HtmlBody is { } html)
                    preview = new HtmlToText().Convert(html);
                incoming.Add(new(folder.UidValidity, id.Id, verified ?? from?.Address ?? "",
                    Clip(message.Subject, 1024), message.Date, verified != null, Clip(preview, 2000), Clip(from?.Name, 256)));
            }
            catch (MessageNotFoundException)
            {
                // A concurrent client removed this delivery between SEARCH and FETCH.
            }
        }
        if (incoming.Count > 0)
            Access.Receive(incoming, _options.AccessControlEnabled);
    }

    /// <summary>Watch an authorized inbox. Acknowledge notices through Access after durable handling.</summary>
    public async IAsyncEnumerable<MailNotice> WatchAsync(int pollIntervalSeconds = 120,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (pollIntervalSeconds is < 10 or > 1500)
            throw new ArgumentOutOfRangeException(nameof(pollIntervalSeconds));
        int idleFailures = 0, backoff = 1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<MailNotice> deliveries;
            try
            {
                deliveries = await PollAsync(cancellationToken).ConfigureAwait(false);
                backoff = 1;
            }
            catch (MailboxException ex) when (ex.Retryable)
            {
                await Task.Delay(TimeSpan.FromSeconds(backoff), cancellationToken).ConfigureAwait(false);
                backoff = Math.Min(60, backoff * 2);
                continue;
            }
            foreach (var notice in deliveries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return notice;
            }

            if (idleFailures < 3)
            {
                try
                {
                    if (await WaitForChangeAsync(cancellationToken).ConfigureAwait(false))
                    {
                        idleFailures = 0;
                        continue;
                    }
                    idleFailures = 3;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    idleFailures++;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(pollIntervalSeconds), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitForChangeAsync(CancellationToken token)
    {
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        using var client = await _transport.OpenAsync(connect.Token).ConfigureAwait(false);
        if (!client.Capabilities.Contains("IDLE"))
            return false;
        var inbox = await OpenFolderAsync(client, "INBOX", null, false, connect.Token).ConfigureAwait(false);
        var (validity, last) = Access.Cursor();
        if (inbox.UidValidity != validity)
            return true;
        if (inbox.Count > 0 && last < uint.MaxValue && (inbox.UidNext == null || inbox.UidNext.Value.Id > last + 1))
        {
            // UID gaps can mean a message was removed before polling. Avoid a tight reconnect loop.
            var range = new UniqueIdRange(new UniqueId(last + 1), UniqueId.MaxValue);
            var ids = await inbox.SearchAsync(SearchQuery.Uids(range), connect.Token).ConfigureAwait(false);
            if (ids.Any(id => id.Id > last))
                return true;
        }

        var duration = TimeSpan.FromMinutes(_provider.Domain is "qq.com" or "foxmail.com" ? 2 : 25);
        using var done = new CancellationTokenSource(duration);
        client.Timeout = (int)duration.TotalMilliseconds + 15000;
        void Changed(object? sender, EventArgs e) => done.Cancel();
        inbox.CountChanged += Changed;
        try
        {
            await client.IdleAsync(done.Token, token).ConfigureAwait(false);
        }
        finally
        {
            inbox.CountChanged -= Changed;
        }
        return true;
    }
}
