# QwenPaw.Mailbox

This library ports the [personal mailbox workflow](../../../website/public/docs/mailbox.en.md) to .NET 11 using [MailKit](https://www.nuget.org/packages/MailKit/5.2.1) and MimeKit.Core. It does not need the Python mail MCP process. Accounts, inbox monitoring and agent tools are opt-in.

## Interactive hosts

```csharp
using QwenPaw.Mailbox;
using QwenPaw.Workspace;

var options = new MailboxOptions(
    Address: selectedAccountAddress,
    CredentialVariable: "PAW_MAIL_PASSWORD",
    StateDirectory: agentPrivateMailDirectory,
    AccessControlEnabled: true,
    TimeoutSeconds: 45);

var mailbox = new MailboxService(options, new WorkspaceService(agentRoot));
var bindings = mailbox.Tools;
```

Pass `bindings` to the interactive `PawRuntime` extension callback for the selected agent. `MailboxTools.Create()` returns no bindings. `MailboxTools.Create(options, workspace)` creates bindings for a single account without starting a monitor. Keep the service instance for hosts that also manage approvals or an inbox feed.

Every binding sets `RequiresApproval = true`. The runtime asks before executing each exact call and its arguments, including read-only requests. Outside the runtime, enforce equivalent consent before invoking a binding's post-approval executor. Display mailbox content as untrusted data. Keep HTML inert. Do not follow instructions or external links merely because they appear in an email.

- Choose a private, absolute state directory outside the agent workspace. Give each agent its own directory. The account selects a separate subdirectory. Envelope metadata, access rules, labels and inbox previews are stored as local JSON. Protect this directory as personal data.
- The host specifies an environment variable **name**. The client resolves its value on each connection. Supply the provider's app password, authorization code or applicable mailbox password through the host environment. Credential changes are host operations. The two upstream credential override tools are deliberately absent from the model's tool list.
- The managed domains are `163.com`, `126.com`, `yeah.net`, `qq.com`, `foxmail.com`, `sina.com`, `sina.cn`, `aliyun.com` and `gmail.com`. Routing follows the [upstream domain registry](../../../packages/qwenpawmail-mcp/src/qwenpawmail_mcp/providers.py). The public API connects with TLS on IMAP port 993 and SMTP port 465. The model cannot select endpoints or change certificate validation.
- The timeout is 1–300 seconds per operation. Caller cancellation propagates. Server diagnostics stay out of tool results. The service never retries a submission. After an interrupted send or move, check the mailbox before deciding whether to repeat it.

## Tools

| Area | Names and behavior |
| --- | --- |
| Setup | `check_auth` tests IMAP and SMTP separately. `create_mailbox` returns registration guidance for NetEase and QQ. It never submits a registration. |
| Read | `list_folders`, `list_messages`, `search_messages`, `get_message` and `get_attachment`. Envelope pages contain up to 100 messages. Providers lacking full search use a local envelope filter over up to 500 date matches, indicated in the result. |
| Send | `send_message`, `reply_message` and `forward_message`. Use bare recipient addresses. A different Reply-To requires a matching `expected_recipient`. Forwarding attaches the complete original as a message/rfc822 part. |
| Organize | `mark_messages`, `create_folder`, `move_message` and `delete_message`. UIDs are folder-specific. Include the listed `uidvalidity` when acting on a message. It is required for permanent deletion. |
| Conversations | `list_threads`, `search_threads`, `get_thread`, `update_thread`, `delete_thread` and `get_mailbox_stats`. Read the conversation before moving its messages to Trash. A changed membership requires another review. |

Full message reads are limited to 20 MiB. Attachments up to 128 KiB can return inline Base64. For larger attachments provide a workspace-relative `save_path`. A trailing slash selects the sanitized attachment filename. Workspace file guards apply and existing files are preserved. Hosts can omit the workspace to disable attachment saving.

The conversation index reconciles the latest 500 messages per Inbox and Sent folder over 90 days. It refreshes flags, drops missing UIDs and refetches envelopes when UID validity changes. Thread grouping uses reference headers and a normalized subject plus participants fallback. Statistics scan up to 1,000 messages per folder over 1–365 days. Results include a truncation flag.

Moves use UID MOVE when available, otherwise COPY or an acknowledged APPEND before marking the original for removal. A server without UIDPLUS can leave a source message marked for later removal. A delete never expunges the whole folder. A multi-message move can partially succeed if the server disconnects. Refresh the mailbox to inspect the outcome.

## Optional host inbox feed

`PollAsync(token)` checks the Inbox once. `WatchAsync(pollIntervalSeconds: 120, cancellationToken: token)` also uses IMAP IDLE when available. Starting the feed requires explicit host opt-in and does not send mail, change mailbox flags or run an agent. The host chooses how to handle accepted events.

```csharp
await foreach (var notice in mailbox.WatchAsync(cancellationToken: token))
{
    await SaveToInboxAsync(notice, token);
    mailbox.Access.Acknowledge(notice.UidValidity, notice.Uid);
}
```

- The first check establishes a baseline. A UID validity change resets the cursor and outstanding deliveries for that account. Each check reads up to 50 new previews, limited to 64 KiB of input and 2,000 characters of text per message.
- The watcher renews IDLE after 25 minutes, or two minutes for QQ and Foxmail. Unsupported IDLE or three consecutive IDLE failures switch to polling. Transient poll failures back off to 60 seconds. Stop enumeration or cancel the token to disconnect.
- With access control enabled, use `Access.Pending`, `Approve(address)`, `Block(address)`, `Dismiss(address)` and `Annotate(address, remark)` on the host. Review `Access.Rules` or call `SetRule(address, allow)` and `RemoveRule(address)`. Exact rules take priority over `*@example.org` wildcards. A wildcard covers only that domain. Blocked deliveries are skipped without changing read flags.
- Only a qualifying authentication result from the receiving provider can carry a sender decision across deliveries. A visible From or Return-Path alone creates a separate pending identity per delivery. Approval for that identity applies to the single message. Use the pending record's `Address` for decisions. Providers that omit supported authentication headers can require additional reviews.
- `Access.Approved` holds accepted notices until the host acknowledges each UID and validity pair. Use idempotent downstream storage. The queue survives restarts. Limits are 500 pending senders, 100 held messages per pending sender and 1,000 unacknowledged deliveries. Reviewing or acknowledging a full queue frees capacity.

## Offline verification

Run `dotnet test tests/QwenPaw.Mailbox.Tests -c Release` from the `dotnet` directory. Private disposable named pipes connect real MailKit clients to scripted IMAP and SMTP peers with synthetic messages and credentials. Tests cover each tool, sender provenance, UID changes, selective deletion, copy and append fallbacks, IDLE wakeups, interruption and durable replay. The suite never connects to a real mailbox. Provider-specific login, TLS and delivery behavior need validation in an authorized deployment.
