using System.Globalization;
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
            case ["save", .. var words] when words.Length > 0:
                Json(await checkpoints.SnapshotAsync(string.Join(" ", words), token));
                return;
            case ["diff", var id]:
                Json(await checkpoints.DiffAsync(id, cancellationToken: token));
                return;
            case ["restore", var id, "--confirm", .. var paths]:
                var diff = await checkpoints.DiffAsync(id, cancellationToken: token);
                if (paths.Any(p => !diff.Any(c => c.Path == p)))
                    throw new ArgumentException("Select only paths from the current diff.");
                var selected = paths.Length == 0 ? diff : diff.Where(c => paths.Contains(c.Path));
                Json(await checkpoints.RestoreAsync(id, selected, token));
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
                files.SetSkillEnabled(name, args[0] == "enable");
                return;
            case ["add", var name, var path]:
                files.SaveSkill(name, await File.ReadAllTextAsync(path, token));
                return;
            case ["delete", var name, "--confirm"]:
                market.Remove(name);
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
