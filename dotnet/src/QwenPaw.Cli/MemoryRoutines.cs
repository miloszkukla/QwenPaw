using System.Globalization;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private static MemoryRoutine Routine(MemoryRoutineKind kind, List<string> args)
    {
        var hint = Option(args, "--hint");
        var topics = Option(args, "--topics") ?? "";
        var model = Flag(args, "--model");
        var mirror = Flag(args, "--mirror");
        var force = Flag(args, "--force");
        var days = int.Parse(Option(args, "--history-days") ?? "30");
        var weekly = double.Parse(Option(args, "--weekly-weight") ?? "0.7", CultureInfo.InvariantCulture);
        var hours = double.Parse(Option(args, "--hours") ?? "24", CultureInfo.InvariantCulture);
        if (args.Count > 0) throw new ArgumentException("See qwenpaw help for memory task options.");
        return new(kind, new(true, topics, force, mirror, days, weekly, hours, model), hint);
    }

    private async Task MemoryRoutineAsync(List<string> args)
    {
        if (args is ["resources", "evidence", var path])
        {
            using var lease = WorkspaceLease.Acquire(host.Root, agentId);
            Json(await host.Memory(agentId).ResourceEvidenceAsync(path, token));
            return;
        }
        var kind = args.ElementAtOrDefault(1) switch
        {
            "papers" => MemoryRoutineKind.Papers,
            "finance" => MemoryRoutineKind.Finance,
            "dream" when args[0] == "schedule" => MemoryRoutineKind.Dream,
            _ => throw new ArgumentException("Choose a memory task listed in qwenpaw help.")
        };
        bool schedule = args[0] == "schedule";
        args.RemoveRange(0, 2);
        if (!schedule)
        {
            var date = Option(args, "--date") is { } day
                ? DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture) : (DateOnly?)null;
            Json(await host.RunMemoryAsync(agentId, Routine(kind, args), date, token));
            return;
        }
        if (args is ["set", var cron, .. var fields])
        {
            var zone = Option(fields, "--timezone") ?? host.MemorySchedule(agentId, kind)?.Job.Schedule.TimeZoneId ?? host.TimeZone.Id;
            var enabled = !Flag(fields, "--paused");
            Json(host.SaveMemorySchedule(agentId, Routine(kind, fields), JobSchedule.Cron(cron, zone), enabled));
            return;
        }
        var current = host.MemorySchedule(agentId, kind);
        if (args is [] or ["show"]) { Json(current); return; }
        var id = current?.Job.Id ?? throw new InvalidOperationException("Set up the memory schedule first.");
        switch (args)
        {
            case ["on"]: host.Scheduler.Resume(id); break;
            case ["off"]: host.Scheduler.Pause(id); break;
            case ["remove"]: Json(new { removed = host.Scheduler.Delete(id) }); return;
            case ["history"]: Json(host.Scheduler.GetHistory(id)); return;
            case ["run"]:
                await host.Scheduler.RunNowAsync(id, token);
                var result = host.Scheduler.GetHistory(id)[0];
                Json(result);
                if (result.Status == JobStatus.Error) throw new InvalidOperationException(result.Error);
                return;
            default: throw new ArgumentException("Use set, show, run, history, on, off or remove.");
        }
        Json(host.MemorySchedule(agentId, kind));
    }
}
