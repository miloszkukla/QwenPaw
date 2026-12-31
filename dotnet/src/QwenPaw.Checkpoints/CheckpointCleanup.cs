using System.Security.Cryptography;
using System.Text.Json;

namespace QwenPaw.Checkpoints;

public sealed partial class WorkspaceCheckpoints
{
    public Task<CheckpointCleanupPlan> PreviewCleanupAsync(bool compact = false,
        CancellationToken cancellationToken = default) => PreviewAsync(reset: false, compact, cancellationToken);

    public Task<CheckpointCleanupPlan> PreviewResetAsync(CancellationToken cancellationToken = default) =>
        PreviewAsync(reset: true, compact: false, cancellationToken);

    public Task<int> ApplyCleanupAsync(string token, bool compact = false, CancellationToken cancellationToken = default) =>
        ApplyMaintenanceAsync(token, reset: false, compact, cancellationToken);

    public Task<int> ResetAsync(string token, CancellationToken cancellationToken = default) =>
        ApplyMaintenanceAsync(token, reset: true, compact: false, cancellationToken);

    private async Task<CheckpointCleanupPlan> PreviewAsync(bool reset, bool compact, CancellationToken token)
    {
        await using var mutex = Acquire(token);
        var history = await ReadHistoryAsync(mutex, token);
        var entries = Entries(await InventoryAsync(mutex, token), history);
        return Plan(history, entries, reset, compact);
    }

    private static CheckpointCleanupPlan Plan(History history, CheckpointTimelineEntry[] entries,
        bool reset, bool compact, bool automaticOnly = false)
    {
        var settings = history.Options;
        var now = DateTimeOffset.UtcNow;
        var autoCutoff = now.AddDays(-settings.KeepDays);
        var recoveryCutoff = now.AddDays(-settings.PreRestoreDays);
        var protectedAuto = entries.Where(item => item.IsHead && item.Kind == CheckpointKind.Automatic)
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (!compact && !reset)
        {
            foreach (var item in entries.Where(item => item.Kind == CheckpointKind.Automatic))
            {
                if (protectedAuto.Count >= settings.MaxAutomatic) break;
                if (protectedAuto.Count < settings.KeepCount || item.CreatedUtc >= autoCutoff)
                    protectedAuto.Add(item.Id);
            }
        }

        var remove = entries.Where(item => reset || (!item.IsHead && item.Kind switch
        {
            CheckpointKind.Automatic => !protectedAuto.Contains(item.Id),
            CheckpointKind.PreRestore => !automaticOnly && item.CreatedUtc < recoveryCutoff,
            _ => false
        })).ToArray();
        // Recompute the same plan under the workspace lock before any deletion. Never accept a path from the caller.
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            history.Scope, history.Revision, history.Options, reset, compact,
            entries = entries.Select(item => new { item.Id, item.Kind, item.IsHead, item.Bytes }),
            remove = remove.Select(item => item.Id)
        });
        return new(Convert.ToHexStringLower(SHA256.HashData(receipt)), remove, entries.Length - remove.Length,
            remove.Sum(item => item.Bytes), reset, compact);
    }

    private async Task<int> ApplyMaintenanceAsync(string receipt, bool reset, bool compact, CancellationToken token)
    {
        if (!CheckpointArchive.IsDigest(receipt))
            throw new ArgumentException("Supply the complete token from a current preview.", nameof(receipt));
        await using var mutex = Acquire(token);
        var history = await ReadHistoryAsync(mutex, token);
        var entries = Entries(await InventoryAsync(mutex, token), history);
        var plan = Plan(history, entries, reset, compact);
        if (plan.Token != receipt)
            throw new InvalidOperationException("Checkpoint history, policy or cleanup selection changed. Preview again.");
        if (!reset && plan.Remove.Count == 0) return 0;
        await CommitMaintenanceAsync(mutex, history, entries, plan, token);
        return plan.Remove.Count;
    }

    private async Task CommitMaintenanceAsync(CheckpointLease mutex, History state, CheckpointTimelineEntry[] entries,
        CheckpointCleanupPlan plan, CancellationToken token)
    {
        var removing = plan.Remove.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (plan.IsReset)
            state = EmptyHistory() with { Revision = state.Revision };
        else
        {
            var remaining = entries.Where(e => !removing.Contains(e.Id)).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            state.AutomaticIds.IntersectWith(remaining);
            foreach (string key in state.Parents.Keys.ToArray())
                if (!remaining.Contains(key) || !remaining.Contains(state.Parents[key])) state.Parents.Remove(key);
            if (state.HeadId != null && !remaining.Contains(state.HeadId)) state = state with { HeadId = null };
        }

        // Move only verified archive IDs to fresh names in this same checked directory.
        // Verify the exact moved files before committing, including each payload digest.
        var staged = new List<(string Source, string Temporary)>();
        try
        {
            foreach (var item in plan.Remove)
            {
                token.ThrowIfCancellationRequested();
                mutex.VerifyLocation();
                string source = Path.Combine(mutex.Directory, item.Id + ".zip");
                string temporary = Path.Combine(mutex.Directory, $".pending-{Guid.NewGuid():N}-{item.Id}.tmp");
                if (!WorkspaceFiles.CheckFile(source)) throw new IOException("A selected checkpoint disappeared.");
                File.Move(source, temporary);
                staged.Add((source, temporary));
                if (!WorkspaceFiles.CheckFile(temporary) || new FileInfo(temporary).Length != item.Bytes)
                    throw new IOException("A selected checkpoint changed.");
                using var archive = CheckpointArchive.OpenChecked(temporary);
                var manifest = await mutex.Store.ReadAsync(archive, item.Id, token);
                foreach (var (relative, expected) in manifest.Files)
                {
                    token.ThrowIfCancellationRequested();
                    await using var stream = await archive.GetEntry("files/" + relative)!.OpenAsync(token);
                    if (await CheckpointArchive.CopyAsync(stream, null, expected.Length, token) != expected.Sha256)
                        throw new InvalidDataException("A selected checkpoint failed payload verification.");
                }
            }
            await WriteHistoryAsync(mutex, state, token);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var (source, temporary) in staged.AsEnumerable().Reverse())
            {
                try { File.Move(temporary, source); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count > 1)
                throw new AggregateException("Cleanup interrupted. Retain the pending files for recovery.", errors);
            throw;
        }

        foreach (var (_, temporary) in staged)
        {
            mutex.VerifyLocation();
            if (!WorkspaceFiles.CheckFile(temporary)) throw new IOException("A pending checkpoint file disappeared.");
            File.Delete(temporary);
        }
    }
}
