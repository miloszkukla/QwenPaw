using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Host;
using QwenPaw.Mcp;
using QwenPaw.Scheduling;

namespace QwenPaw.Diagnostics;

internal sealed partial class Inspection
{
    // Match JobStore's persisted format without acquiring its lease or reconciling active jobs.
    private sealed record ScheduleFile(int Version, ScheduleEntry[] Jobs);
    private sealed record ScheduleEntry(ScheduledJob Job, DateTimeOffset? NextRunAt, JobRun? Running, JobRun[] History);
    private static readonly JsonSerializerOptions ScheduleJson = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter<JobTrigger>(), new JsonStringEnumConverter<JobStatus>() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private void CheckSchedules(string root, Snapshot db, string agentId)
    {
        Check("schedule.file", "Schedules", "The schedule file, task ownership or timing rules are invalid.",
            "Check the saved schedules and time zones or restore a known-good schedule file.", () =>
            {
                if (LocalFiles.FileAt(Path.Combine(root, "jobs.json")) is not { } file)
                {
                    Skip("schedule.file", "Schedules", "No schedules have been saved.");
                    return;
                }
                var state = JsonSerializer.Deserialize<ScheduleFile>(LocalFiles.Read(file, 8 * 1024 * 1024), ScheduleJson);
                if (state is not { Version: 1, Jobs.Length: <= 4096 }) throw new InvalidDataException();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                int count = 0, failed = 0, late = 0;
                var now = DateTimeOffset.UtcNow;
                foreach (var item in state.Jobs)
                {
                    Token.ThrowIfCancellationRequested();
                    item.Job.Validate();
                    var job = item.Job;
                    var plan = JobPlan.From(job);
                    if (!ids.Add(job.Id) || string.IsNullOrWhiteSpace(plan.AgentId) ||
                        db.Read("SELECT id FROM agents WHERE id=$id", plan.AgentId) == null)
                        throw new InvalidDataException();
                    if (plan.AgentId != agentId) continue;
                    if (string.IsNullOrWhiteSpace(plan.Title) || string.IsNullOrWhiteSpace(plan.Prompt) ||
                        item.Running is { Status: not JobStatus.Running } || item.History.Any(run =>
                            run == null || !Enum.IsDefined(run.Status) || run.Status == JobStatus.Running))
                        throw new InvalidDataException();
                    if (plan.Heartbeat != null)
                    {
                        var expected = plan.Heartbeat.Create(agentId, job.Enabled, now);
                        if (plan.Memory != null || expected.Id != job.Id || expected.TimeoutSeconds != job.TimeoutSeconds ||
                            expected.Schedule.Expression != job.Schedule.Expression ||
                            expected.Schedule.RepeatEverySeconds != job.Schedule.RepeatEverySeconds ||
                            expected.Schedule.TimeZoneId != job.Schedule.TimeZoneId)
                            throw new InvalidDataException();
                    }
                    else if (plan.Memory != null)
                    {
                        plan.Memory.Validate();
                        if (job.Id != $"memory:{agentId}:{plan.Memory.Kind}") throw new InvalidDataException();
                    }
                    else if (job.Id.StartsWith("heartbeat:", StringComparison.Ordinal) ||
                        job.Id.StartsWith("memory:", StringComparison.Ordinal))
                        throw new InvalidDataException();

                    count++;
                    if (!job.Enabled) continue;
                    if (item.History.FirstOrDefault()?.Status == JobStatus.Error) failed++;
                    if (item.Running != null ? (now - item.Running.StartedAt).TotalSeconds > job.TimeoutSeconds + 60 :
                        item.NextRunAt is { } next && (now - next).TotalSeconds > Math.Max(job.MisfireGraceSeconds, 300))
                        late++;
                }
                if (count == 0) Skip("schedule.file", "Schedules", "No schedules for this agent.");
                else Pass("schedule.file", "Schedules", $"Validated {count} saved schedules for this agent.");
                if (failed > 0) Warn("schedule.failures", "Schedules", $"{failed} enabled schedules last ended in an error.",
                    "Review recent runs in Schedules before retrying.");
                if (late > 0) Warn("schedule.overdue", "Schedules", $"{late} enabled schedules appear overdue.",
                    "Check scheduler status and the clock before resuming.");
            });
    }

    private void CheckConnectors(Snapshot db, string agentId)
    {
        Check("connector.config", "MCP", "One or more connector definitions are invalid.",
            "Review endpoints, command paths and login settings. Use HTTPS or loopback HTTP.", () =>
            {
                var connectors = JsonSerializer.Deserialize<Connector[]>(db.Setting("mcp:" + agentId) ?? "[]", Records);
                if (connectors is not { Length: <= 256 }) throw new InvalidDataException();
                if (connectors.Length == 0)
                {
                    Skip("connector.config", "MCP", "No connectors configured for this agent.");
                    return;
                }
                var names = new HashSet<string>(StringComparer.Ordinal);
                int unavailable = 0, missing = 0, queries = 0;
                foreach (var spec in connectors)
                {
                    Token.ThrowIfCancellationRequested();
                    if (!names.Add(spec.Name) || spec.AllowedTools?.Any(string.IsNullOrWhiteSpace) == true ||
                        spec.Arguments?.Any(arg => arg == null || arg.Contains('\0')) == true)
                        throw new InvalidDataException();
                    switch (spec.ToServer())
                    {
                        case StdioMcpServer local:
                            if (spec.TokenVariable != null || db.Setting($"login:{agentId}:mcp:{spec.Name}") != null)
                                throw new InvalidDataException();
                            if (!LocalFiles.Executable(local.Command)) unavailable++;
                            break;
                        case StreamableHttpMcpServer remote:
                            var endpoint = remote.Endpoint;
                            if (endpoint.UserInfo != "" || endpoint.Fragment != "" ||
                                !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) ||
                                spec.Arguments is { Length: > 0 })
                                throw new InvalidDataException();
                            if (endpoint.Query != "") queries++;
                            var login = HasLogin(db, agentId, spec.Name, endpoint, true);
                            if (spec.TokenVariable is { } variable)
                            {
                                if (login) throw new InvalidDataException();
                                if (!CredentialPresent(variable, true)) missing++;
                            }
                            break;
                    }
                }
                Pass("connector.config", "MCP", $"Validated {names.Count} connector definitions without connecting.");
                if (unavailable > 0) Warn("connector.command", "MCP", $"{unavailable} local commands are unavailable.",
                    "Check the absolute paths and executable permissions.");
                if (missing > 0) Warn("connector.credentials", "MCP", $"{missing} credential variables are missing or invalid.",
                    "Set dedicated printable credential variables for this process.");
                if (queries > 0) Warn("connector.query", "MCP", $"{queries} connector URLs include query parameters.",
                    "Check that URLs contain no secrets and use a credential variable when needed.");
            });
    }
}
