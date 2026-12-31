using System.Globalization;
using QwenPaw.Checkpoints;
using QwenPaw.Market;
using QwenPaw.Runtime;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task FilesAsync(string[] args)
    {
        using var lease = WorkspaceLease.Acquire(host.Root, agentId);
        var files = host.Workspace(agentId);
        switch (args)
        {
            case [] or ["list"] or ["list", _]:
                Json(files.ListFiles(args.ElementAtOrDefault(1) ?? "."));
                return;
            case ["read", var path]:
                Print(await files.ReadTextAsync(path, token));
                return;
            case ["mkdir", var path]:
                files.CreateDirectory(path);
                return;
            case ["put", var source, var path]:
                if (new FileInfo(source).Length > QwenPaw.Workspace.WorkspaceService.MaxFileBytes)
                    throw new InvalidDataException("This file exceeds the workspace limit.");
                await files.WriteBytesAsync(path, await File.ReadAllBytesAsync(source, token), token);
                return;
            case ["delete", var path, "--confirm"]:
                files.DeleteFile(path);
                return;
            default: throw new ArgumentException("See qwenpaw help for file management.");
        }
    }

    private async Task CheckpointsAsync(string[] args)
    {
        var checkpoints = host.Checkpoints(agentId);
        switch (args)
        {
            case [] or ["list"]:
                Json(await checkpoints.ListAsync(token));
                return;
            case ["save" or "snapshot", .. var words]:
                List<string> options = [.. words];
                var chat = Option(options, "--chat");
                var title = options.Count > 0 ? string.Join(" ", options) : $"Workspace · {DateTime.Now:g}";
                Json(await host.SnapshotAsync(agentId, title, chat, token));
                return;
            case ["auto"] or ["auto", "on" or "off"]:
                var current = await checkpoints.GetOptionsAsync(token);
                Json(args.Length == 1 ? current :
                    await checkpoints.SetOptionsAsync(current with { Automatic = On(args[1]) }, token));
                return;
            case ["retention", var count, var days, var before, var max, var seconds]:
                var config = await checkpoints.GetOptionsAsync(token);
                Json(await checkpoints.SetOptionsAsync(new CheckpointOptions(config.Automatic, int.Parse(count),
                    int.Parse(days), int.Parse(before), double.Parse(seconds, CultureInfo.InvariantCulture), int.Parse(max)), token));
                return;
            case ["timeline", .. var limit] when limit.Length <= 1:
                Json(await checkpoints.TimelineAsync(limit.Length == 0 ? 20 : int.Parse(limit[0]), token));
                return;
            case ["diff", var id]:
                Json((await checkpoints.PreviewRestoreAsync(id, token)).Changes);
                return;
            case ["reopen", var id]:
                Json(await host.ReopenCheckpointAsync(agentId, id, token: token));
                return;
            case ["restore", var id]:
                Json(await checkpoints.PreviewRestoreAsync(id, token));
                return;
            case ["restore", var id, "--confirm", .. var paths]:
                var preview = await checkpoints.PreviewRestoreAsync(id, token);
                bool remove = paths is ["--allow-deletes", ..];
                if (remove) paths = paths[1..];
                var selected = paths.Length == 0 ? preview.Changes.Select(c => c.Path) : paths;
                Json(await checkpoints.RestoreSelectedAsync(preview, selected, remove, token));
                return;
            case ["gc"] or ["gc", "--compact"]:
                Json(await checkpoints.PreviewCleanupAsync(args.Length == 2, token));
                return;
            case ["gc", "--confirm", _] or ["gc", "--compact", "--confirm", _]:
                Json(await checkpoints.ApplyCleanupAsync(args[^1], args.Length == 4, token));
                return;
            case ["reset"]:
                Json(await checkpoints.PreviewResetAsync(token));
                return;
            case ["reset", "--confirm", var key]:
                Json(await checkpoints.ResetAsync(key, token));
                return;
            default: throw new ArgumentException("See qwenpaw help for checkpoints.");
        }
    }

    private async Task SkillsAsync(string[] args)
    {
        using var lease = WorkspaceLease.Acquire(host.Root, agentId);
        var files = host.Workspace(agentId);
        var market = new SkillMarket(files);
        switch (args)
        {
            case [] or ["list"]:
                Json(market.ListInstalled());
                return;
            case ["show", var name]:
                Print(files.ReadSkill(name));
                return;
            case ["enable" or "disable", var name]:
                if (args[0] == "enable" && market.ScanInstalled(name).Blocked)
                    throw new InvalidOperationException("Review the blocked findings with skills scan before enabling this skill.");
                files.SetSkillEnabled(name, args[0] == "enable");
                return;
            case ["scan", var name]:
                Json(market.ScanInstalled(name));
                return;
            case ["history", var name]:
                Json(market.History(name));
                return;
            case ["rollback", var name, var revision, .. var confirmation]:
                var previous = market.PreviewRollback(name, revision);
                if (confirmation.Length == 0) Json(previous);
                else if (confirmation is ["--confirm", var expected] &&
                    previous.Sha256.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    Json(market.Rollback(previous));
                else throw new ArgumentException("Supply the SHA-256 of the reviewed revision.");
                return;
            case ["add", var name, var path]:
                files.SaveSkill(name, await File.ReadAllTextAsync(path, token));
                return;
            case ["delete", var name, "--confirm"]:
                var installed = market.ListInstalled(name).Single(s => s.Name == name);
                if (installed.Managed) market.Remove(name, installed.Revision);
                else files.DeleteSkill(name);
                return;
            case ["search", var catalog, .. var words]:
                using (var client = SkillMarket.CreateCatalogClient())
                    Json(await new SkillMarket(files, client).SearchAsync(string.Join(" ", words),
                        catalog, cancellationToken: token));
                return;
            case ["preview" or "install" or "update", var archive, .. var rest]:
                var preview = await market.PreviewArchiveAsync(archive, token);
                if (args[0] == "preview") Json(preview);
                else if (rest is [var digest] && preview.Sha256.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    Json(args[0] == "install" ? market.Install(preview) : market.Update(preview));
                else throw new ArgumentException("Review the package with skills preview and pass its SHA-256.");
                return;
            default: throw new ArgumentException("See qwenpaw help for skills.");
        }
    }

    private async Task MemoryAsync(string[] args)
    {
        if (args is ["backend", .. var remote])
        {
            await RemoteMemoryAsync([.. remote]);
            return;
        }
        if (args is ["powercontext", .. var power])
        {
            await PowerContextAsync([.. power]);
            return;
        }
        if (args is ["resources" or "schedule", ..])
        {
            await MemoryRoutineAsync([.. args]);
            return;
        }
        using var lease = WorkspaceLease.Acquire(host.Root, agentId);
        var notes = host.Memory(agentId);
        switch (args)
        {
            case [] or ["list"]:
                Json(host.Workspace(agentId).ListMemory());
                return;
            case ["search", .. var words] when words.Length > 0:
                Json(await notes.SearchAsync(string.Join(" ", words), cancellationToken: token));
                return;
            case ["tags"]:
                Json(await notes.TagsAsync(token));
                return;
            case ["links", var path]:
                Json(await notes.BacklinksAsync(path, token));
                return;
            case ["auto", var state]:
                Store.SetSetting("memory-auto:" + agentId, On(state) ? "1" : null);
                return;
            case ["capture", var id]:
                var chat = host.Chat(id);
                if (chat.AgentId != agentId) throw new ArgumentException("Select the owner of the chat first.");
                Json(await notes.CaptureAsync(chat, Store.History(id), token));
                return;
            case ["digest", var day]:
                Json(await notes.ConsolidateAsync(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), token));
                return;
            case ["dream", var target, .. var rest]:
                var options = rest.ToList();
                var model = Flag(options, "--model");
                var hint = options.Count == 0 ? null : string.Join(" ", options);
                var date = DateOnly.ParseExact(target, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                Json(await host.Memory(agentId, model).AutoDreamAsync(date, hint, token));
                return;
            case ["topics", var category, .. var words] when words.Length > 0:
                Json(await notes.SearchDigestAsync(string.Join(" ", words), category == "all" ? null : category,
                    cancellationToken: token));
                return;
            case ["evidence", var digest]:
                Json(await notes.DreamEvidenceAsync(digest, token));
                return;
            case ["evidence", var digest, var source]:
                Json(await notes.ResolveDreamEvidenceAsync(digest, source, token));
                return;
            default: throw new ArgumentException("See qwenpaw help for memory.");
        }
    }
}
