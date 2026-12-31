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

## Telegram and Slack

The adapters support incoming and outgoing text. Telegram uses long polling with `TELEGRAM_BOT_TOKEN`. Use a single poller with the webhook disabled. Slack uses Socket Mode with `SLACK_APP_TOKEN` and the Web API with `SLACK_BOT_TOKEN`. Supply tokens through the process environment. Replace the sample IDs with exact platform IDs. Inbound messages must match both allowlists. Outbound calls check the destination conversation. Empty lists deny access.

```csharp
using QwenPaw.Channels;

public sealed class Bot(Func<IncomingMessage, CancellationToken, Task> enqueue) : IChannelHandler
{
    public Task HandleAsync(IncomingMessage message, CancellationToken ct) => enqueue(message, ct);

    public static ITextChannel Open(string service) => service switch
    {
        "telegram" => new TelegramChannel(new ChannelAccess(["42"], ["-1001"]), requireMention: true),
        "slack" => new SlackChannel(new ChannelAccess(["U123"], ["C123"])),
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    public async Task ListenAsync(string service, CancellationToken stop)
    {
        using var channel = Open(service);
        await channel.RunAsync(this, stop);
    }

    public static async Task<IReadOnlyList<string>> ReplyAsync(
        IncomingMessage accepted, string reply, CancellationToken ct)
    {
        using var channel = Open(accepted.Channel);
        return await channel.SendAsync(accepted.Target, reply, ct);
    }
}
```

`ListenAsync` connects to the selected service. `ReplyAsync` sends real messages when invoked. Persist or enqueue each accepted event quickly before returning from `HandleAsync` so acknowledgement can follow. Deduplicate using the bot identity, `Channel` and `EventId`. Enforce session grants separately from the adapter's routing key. `Target` retains the Telegram topic or Slack thread. Long replies can yield several receipt IDs and may be partially delivered if a request fails.

Use one receiver per bot. Cancel and await it before disposal. The host handles retry after transport errors, durable deduplication and recovery. These libraries do not provide media transfer or a durable outbox.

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
