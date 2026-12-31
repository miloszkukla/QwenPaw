# Native .NET integrations

Each library targets `net11.0` and can be referenced independently from `src/`. Only the MCP library needs an additional runtime package, `ModelContextProtocol.Core` 2.2.0. Examples use implicit usings and take host callbacks. The host chooses the authorized user, session and workspace before creating any of these objects. Keep private state directories outside agent-writable workspaces.

## Scheduled jobs

Use one `JobScheduler` per local state file. Pass an executor that validates the payload, honors the cancellation token and throws on failure. The example registers missing jobs once so a restart preserves paused jobs and completed one-time schedules.

```csharp
using QwenPaw.Scheduling;

public static class Schedules
{
    public static async Task StartAsync(string stateFile,
        Func<JobExecution, CancellationToken, Task> execute, CancellationToken stop)
    {
        using var jobs = new JobScheduler(stateFile, execute);
        var known = jobs.ListJobs().Select(item => item.Job.Id).ToHashSet();
        if (!known.Contains("morning"))
            jobs.Upsert(new ScheduledJob("morning",
                JobSchedule.Cron("0 9 * * mon-fri", "America/New_York"), "report"));
        if (!known.Contains("reminder"))
            jobs.Upsert(new ScheduledJob("reminder",
                JobSchedule.Once(DateTimeOffset.UtcNow.AddMinutes(5)), "remind"));

        await jobs.RunAsync(stop);
    }
}
```

- `RunAsync` polls until cancellation, drains callbacks, then propagates cancellation. Use `RunDueAsync(ct)` for a host-driven tick. `RunNowAsync(id, ct)` can also execute a paused job and leaves its next scheduled time intact.
- `ListJobs()`, `Pause(id)`, `Resume(id)`, `Delete(id)` and `GetHistory(id)` support management. History keeps the last 50 outcomes per job. A callback can read `execution.Job.Payload`, `execution.Trigger` and `execution.ScheduledAt`. Keep credentials out of payloads and exception messages.
- Cron uses minute, hour, day, month and weekday, with Sunday numbered 0 or 7. Both day fields must match. A skipped local time has no occurrence. A repeated local time has two. `OnceLocal` rejects ambiguous or invalid wall times. For a fixed two-day interval use `JobSchedule.Once(instant, repeatEveryDays: 2, repeatCount: 3)`.
- The versioned JSON file holds the schedule cursor and history. Each scheduled slot is claimed before dispatch. Restart marks an interrupted claim cancelled without replaying it. Overdue slots coalesce to the latest slot, subject to the 600-second default grace period. Overlaps are skipped. The default 120-second timeout requires cooperative cancellation.

## MCP discovery and calls

Use an operator-approved executable or server endpoint. The placeholders below illustrate two separate trusted configurations. Replace them only with settings approved by the host. This policy allows exactly the example arguments and the approved server instance.

```csharp
using System.Text.Json;
using QwenPaw.Mcp;

public sealed class Echo : IMcpAuthorizer
{
    private readonly McpServer approved;

    public Echo(bool local)
    {
        approved = local
            ? new StdioMcpServer("echo", "/opt/tools/echo-server", [])
                { WorkingDirectory = "/opt/tools", AllowedTools = ["echo"] }
            : new StreamableHttpMcpServer("echo", new Uri("https://example.test/mcp"))
                { AllowedTools = ["echo"], BearerTokenEnvironmentVariable = "ECHO_TOKEN" };
    }

    public ValueTask<bool> AuthorizeAsync(McpTrustRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var permitted = request.Operation switch
        {
            McpOperation.Connect or McpOperation.Discover => true,
            McpOperation.Call => request.Tool?.Name == "echo" &&
                request.Arguments is { } args &&
                JsonElement.DeepEquals(args, JsonSerializer.SerializeToElement(new { text = "hello" })),
            _ => false
        };
        return ValueTask.FromResult(ReferenceEquals(request.Server, approved) && permitted);
    }

    public async Task<int> CallAsync(CancellationToken ct)
    {
        await using var client = await McpConnection.ConnectAsync(approved, this, ct);
        var tools = await client.DiscoverAsync(ct);
        var echo = tools.Single(tool => tool.Name == "echo");
        var args = JsonSerializer.SerializeToElement(new { text = "hello" });
        var result = await client.CallToolAsync(echo.Name, args, ct);
        if (result.IsError == true)
            throw new InvalidOperationException("Echo reported a tool error.");
        return result.Content.Count;
    }
}
```

`ConnectAsync` requests authorization before launching a process or looking up credentials. Stdio uses absolute executable and working directory paths and explicit arguments. Map child variable names to host variable names through `EnvironmentVariables`. Streamable HTTP accepts HTTPS or loopback HTTP, blocks redirects and resolves `BearerTokenEnvironmentVariable` and `HeaderEnvironmentVariables` at connection time. Reconnect after credential rotation.

Discovery is required before calls. An empty `AllowedTools` denies every tool. A null value admits all discovered names to the catalog, subject to the authorizer. A tool has a normalized `Name`, original `ServerToolName` and JSON schema. The connection serializes operations and clears the catalog on failed refresh. Avoid re-entering the same connection in the authorizer. Treat tool descriptions, results and schemas as untrusted input. The adapter covers tools, with no OAuth login, prompt or resource API.

## Messaging channels

All ten adapters implement `ITextChannel`. Create one instance per configured bot and keep it alive for both receiving and sending. Pass the receiving instance to the reply path, especially for OneBot, where API acknowledgements arrive on the inbound socket. The host owns the mapping between bot instance, workspace and user.

`ChannelAccess` compares exact, case-sensitive platform IDs. Inbound messages must match both the sender and conversation allowlists. Outbound calls check the destination conversation. Empty lists deny access. Replace the sample IDs with your own. Resolve credentials from the environment, with separate variable names per bot when needed.

```csharp
using QwenPaw.Channels;

public sealed class Bot(Func<IncomingMessage, CancellationToken, Task> enqueue) : IChannelHandler
{
    public Task HandleAsync(IncomingMessage message, CancellationToken ct) => enqueue(message, ct);

    public static ITextChannel Open(string service) => service switch
    {
        "telegram" => new TelegramChannel(new ChannelAccess(["42"], ["-1001"]), requireMention: true),
        "slack" => new SlackChannel(new ChannelAccess(["U123"], ["C123"])),
        "discord" => new DiscordChannel(new ChannelAccess(["42"], ["51", "53"]), requireMention: true),
        "matrix" => new MatrixChannel(new ChannelAccess(["@alice:example.org"], ["!room:example.org"]),
            new Uri("https://matrix.example.org"), "@bot:example.org"),
        "mattermost" => new MattermostChannel(new ChannelAccess(["userID"], ["channelID"]),
            new Uri("https://chat.example.org")),
        "onebot" => new OneBotChannel(new ChannelAccess(["42"], ["42", "group:17"]),
            selfId: 123, port: 6199, requireMention: true),
        "dingtalk" => new DingTalkChannel(new ChannelAccess(["sender-id"], ["dm:staff-id", "group:cid123"])),
        "feishu" => new FeishuChannel(new ChannelAccess(["ou_alice"], ["ou_alice", "oc_group"]),
            requireMention: true, ignoreMentionAll: true),
        "qq" => new QQChannel(new ChannelAccess(["memberID"], ["qq:group:groupID"]), requireMention: true),
        "wecom" => new WeComChannel(new ChannelAccess(["alice"], ["alice", "groupChatID"])),
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    public async Task ListenAsync(ITextChannel channel, CancellationToken stop) =>
        await channel.RunAsync(this, stop);

    public static Task<IReadOnlyList<string>> ReplyAsync(
        ITextChannel channel, IncomingMessage accepted, string reply, CancellationToken ct)
    {
        if (channel.Name != accepted.Channel)
            throw new InvalidOperationException("The reply must use the receiving channel.");
        return channel.SendAsync(accepted.Target, reply, ct);
    }
}
```

| Adapter | Default credential variables | Setup and addressing |
| --- | --- | --- |
| Telegram | `TELEGRAM_BOT_TOKEN` | Disable webhooks and use a single long poller. Allowlist chat IDs, including the minus sign for groups. Replies preserve the topic. |
| Slack | `SLACK_BOT_TOKEN`, `SLACK_APP_TOKEN` | Enable Socket Mode and subscribe to the intended message and mention events. Allowlist conversation IDs. Replies preserve the thread. |
| Discord | `DISCORD_TOKEN` | Enable the Message Content intent and grant View Channel, Send Messages and Send Messages in Threads where needed. Allowlist the actual channel or thread ID as `ConversationId`. Leave `ThreadId` null. |
| Matrix | `MATRIX_ACCESS_TOKEN` | Supply a homeserver base URI, the bot's full user ID, exact sender IDs and joined unencrypted room IDs. The account must match `whoami`. |
| Mattermost | `MATTERMOST_BOT_TOKEN` | Supply a server base URI including any deployment subpath. The adapter appends `api/v4/`. Use user and channel IDs. Group replies retain the original root post. |
| OneBot v11 | `ONEBOT_ACCESS_TOKEN` | Configure a Universal reverse WebSocket peer at `ws://127.0.0.1:6199/ws`. Supply the bot's numeric QQ ID as `selfId` and send the same `X-Self-ID` header. Allowlist direct QQ IDs and `group:<id>` separately. |
| DingTalk | `DINGTALK_CLIENT_ID`, `DINGTALK_CLIENT_SECRET`, optional `DINGTALK_ROBOT_CODE` | Enable an enterprise Stream robot and REST send permissions. Match senders by `senderId`. Allowlist `dm:<senderStaffId>` and `group:<conversationId>` separately. |
| Feishu or Lark | `FEISHU_APP_ID`, `FEISHU_APP_SECRET` | Enable the bot, long connection, [message receipt and send scopes](https://open.feishu.cn/document/uAjLw4CM/ukTMukTMukTM/reference/im-v1), and the `im.message.receive_v1` event. Match sender open IDs. Direct targets use `ou_…` open IDs, groups use `oc_…` chat IDs. |
| QQ | `QQ_APP_ID`, `QQ_CLIENT_SECRET` | Configure Gateway events and any required IP allowlist. Match the actual user or member open ID, or guild author ID. Conversation keys are `qq:c2c:<user>`, `qq:group:<group>`, `qq:guild:<channel>` or `qq:dm:<guild>`. |
| WeCom AI Bot | `WECOM_BOT_ID`, `WECOM_SECRET` | Enable a WebSocket AI Bot. Allowlist actual sender user IDs, direct and group chat IDs, and direct user IDs when a direct chat ID is absent or for proactive sends. |

### Protocol options

- `DiscordChannel(access, requireMention: false, acceptBotMessages: false, botTokenVariable: "DISCORD_TOKEN")` uses one Gateway shard, heartbeats, reconnect and session resumption. It suppresses outbound pings. Session and duplicate tracking are in memory.
- `MatrixChannel(access, homeserver, userId, requireMention: true, accessTokenVariable: "MATRIX_ACCESS_TOKEN", since: null)` skips the initial historical batch on a fresh start. Save `NextBatch` per homeserver, account and device, then pass it as `since` to resume. Handle duplicate event IDs after a failed batch. The adapter checks room state before each send and refuses encrypted or incomplete room state. It does not join invites, decrypt messages or backfill truncated timelines.
- `MattermostChannel(access, endpoint, threadFollowWithoutMention: false, botTokenVariable: "MATTERMOST_BOT_TOKEN")` checks REST identity and authenticates a WebSocket. Group messages require a mention. Opting into thread following allows later posts in a previously accepted group thread without another mention. Direct messages keep a channel session.
- `OneBotChannel(access, selfId, port: 6199, requireMention: false, shareSessionInGroup: false, accessTokenVariable: "ONEBOT_ACCESS_TOKEN", apiTimeout: null)` binds IPv4 loopback at `/ws` or `/ws/`. Use an Authorization header with the Bearer or Token scheme. Query credentials are rejected. The adapter accepts one peer at a time, parses CQ strings and segment arrays, and uses per-sender group sessions unless sharing is enabled. Send on the connected instance. Each action needs a matching echo and receipt within 30 seconds by default. A disconnect or timeout can leave delivery uncertain.
- `DingTalkChannel(access, requireMention: false, shareSessionInGroup: false)` supports [Stream callbacks](https://opensource.dingtalk.com/developerpedia/docs/learn/stream/protocol/) and REST text delivery on `dingtalk.com`. It acknowledges a handled message after the callback returns. The robot code defaults to the client ID. Use `clientIdVariable`, `clientSecretVariable` and `robotCodeVariable` for separate bots. A direct sender needs a staff ID. Scope short legacy session IDs by full destination, bot and principal. Session webhooks and cards are unsupported.
- `FeishuChannel(access, requireMention: false, ignoreMentionAll: false, useLark: false)` uses Feishu by default. Choose `useLark: true` for Lark. Pass `appIdVariable` and `appSecretVariable` for isolated accounts. The [binary event protocol](https://github.com/larksuite/oapi-sdk-python/blob/v2_main/lark_oapi/ws/client.py) uses heartbeat frames and multipart reassembly. The adapter limits events to 1 MiB and retains 4,096 recent message bindings. A thread reply uses the incoming source message ID. Sessions include the full destination and optional thread ID. Only self-built app text events are supported.
- `QQChannel(access, requireMention: false)` uses [Tencent's bot API](https://github.com/tencent-connect/qqbot-nodejs/blob/main/USAGE.md). Customize `appIdVariable` and `clientSecretVariable` for each bot. Forward the complete incoming target for a passive reply. The 1,000 most recent source bindings and their reply sequences live in memory. A bare conversation target requests proactive delivery, subject to provider permissions. The adapter sends completed text messages and omits QR binding and incremental updates.
- `WeComChannel(access)` uses the [WeCom AI Bot WebSocket protocol](https://github.com/WecomTeam/wecom-aibot-python-sdk/blob/master/aibot/ws.py). Customize `botIdVariable` and `secretVariable` per bot. Only use the optional `endpoint` override with an operator-approved WSS server that may receive both credentials. Wait for `IsConnected` before proactive Markdown delivery. Forward the incoming target for a native reply. Its opaque route expires at disconnect or eviction from the last 2,000 callbacks. A receipt can contain a request or stream ID if the server omits a message ID. Incoming text and voice transcripts are supported. Uploads and cards are outside this adapter.

DingTalk, Feishu and QQ cache short-lived tokens per adapter instance and serialize refreshes. Recreate an adapter after rotating its environment credentials. For QQ, Feishu and WeCom, keep the full incoming `ChannelTarget` on the same instance. Its `ThreadId` can carry reply metadata and must never be reconstructed from user text.

For Matrix and Mattermost, use a trusted HTTPS server or loopback HTTP endpoint. Credentials stay on the configured service and HTTP redirects are disabled. Keep tokens out of URLs, logs and stored routing data.

`ListenAsync` starts the receiver. `ReplyAsync` sends real messages when invoked. Persist or enqueue each accepted event quickly before returning from `HandleAsync` so acknowledgement can follow. Deduplicate using the bot identity, `Channel` and `EventId`. Enforce session grants separately from routing keys. Long replies can yield several receipt IDs and may be partially delivered if a request fails.

Use one receiver per bot. Cancel and await it before disposal. The host handles retry after transport errors, durable deduplication and recovery. These text adapters do not provide media transfer or a durable outbox.

## File checkpoints

Use one trusted storage root separate from the workspace. Supply a stable, host-derived session key that includes the tenant, user, channel and session identity. The archive path contains hashes of the workspace and scope. Names are display metadata. Use complete checkpoint IDs for requests.

```csharp
using QwenPaw.Checkpoints;

public sealed class Revisions(string workspace, string storage, string sessionKey, IWorkspaceGuard guard)
{
    private readonly WorkspaceCheckpoints files = new(workspace, storage, sessionKey, guard);

    public Task<CheckpointInfo> CaptureAsync(CancellationToken ct) =>
        files.SnapshotAsync("Before edit", ct);

    public async Task<CheckpointInfo?> ReviewAsync(string id,
        Func<IReadOnlyList<FileChange>, Task<string[]>> select, CancellationToken ct)
    {
        var preview = await files.DiffAsync(id, cancellationToken: ct);
        var approved = await select(preview);
        if (approved.Length == 0)
            return null;

        var byPath = preview.ToDictionary(change => change.Path, StringComparer.Ordinal);
        return await files.RestoreAsync(id, approved.Select(path => byPath[path]), ct);
    }
}
```

Implement `IWorkspaceGuard.QuiesceAsync(string workspace, CancellationToken cancellationToken)` to pause writers and return a `ValueTask<IAsyncDisposable>` lease that resumes them. The guard may be omitted for an already exclusive workspace. A shared lock file rejects overlapping operations on the same workspace under one storage root. Quiesce other processes separately.

- `ListAsync()` returns the newest checkpoints first. `DiffAsync(firstId, secondId)` compares archives. Omitting the second ID previews differences against current files. Each `FileChange` includes the path, kind, before and after fingerprints with SHA-256, byte length and Unix permissions where available.
- Show the preview before collecting selections. An **added** file would be deleted on restore. A **deleted** file would be recreated. The service rejects empty, duplicate or stale selections. A successful restore returns the pre-restore checkpoint. To undo, preview that checkpoint and approve the desired paths.
- Files are streamed to private ZIP archives with a 16 MiB manifest limit. File replacement uses a temporary file in the target directory. Once mutation begins the service completes the transaction or attempts rollback before returning. If rollback also fails, inspect the recovery ID in the aggregate exception. A process crash can leave a partly applied restore.
- This is a regular-file snapshot format. It excludes QwenPaw runtime state, sessions, memory, common private and generated files, and links or reparse points. Linux additionally pins parent directories through `/proc/self/fd` and checks regular files with `statx`. File-name filters cannot identify arbitrary secrets. Protect archives like the workspace itself. The host owns retention. Empty directories, conversation state, Git history and upstream shadow repositories are outside this format.

## Offline verification

From `dotnet/` with the .NET 11 SDK, run the four projects individually. The tests use temporary workspaces and state files, an MCP child process, and local HTTP and WebSocket fakes. No production tokens or live sends are required.

```sh
dotnet test tests/QwenPaw.Scheduling.Tests
dotnet test tests/QwenPaw.Mcp.Tests
dotnet test tests/QwenPaw.Channels.Tests
dotnet test tests/QwenPaw.Checkpoints.Tests
```
