using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("QwenPaw.Checkpoints.Tests")]

namespace QwenPaw.Checkpoints;

public sealed partial class WorkspaceCheckpoints
{
    internal TimeProvider DebounceClock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Call after successfully persisting an interactive response. Skip commands, disabled scopes and unchanged files.
    /// The query is used only for command detection. It is never written to checkpoint metadata.
    /// </summary>
    public Task<CheckpointInfo?> TryAutoSnapshotAsync(string? query = null, CancellationToken cancellationToken = default) =>
        TryAutoSnapshotAfterTurnAsync(query, null, cancellationToken);

    public bool HasSettings => File.Exists(Path.Combine(directory, scope, StateFile));

    public async Task<CheckpointInfo?> TryAutoSnapshotAfterTurnAsync(string? query, ConversationAnchor? conversation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (query?.TrimStart().StartsWith('/') == true) return null;
        string pending = Guid.NewGuid().ToString("N");
        TimeSpan delay;
        await using (var mutex = await AcquireAutomaticAsync(cancellationToken))
        {
            var history = await ReadHistoryAsync(mutex, cancellationToken);
            if (!history.Options.Automatic) return null;
            delay = TimeSpan.FromSeconds(history.Options.DebounceSeconds);
            if (delay == TimeSpan.Zero) return await CaptureAsync(mutex, history, conversation, cancellationToken);
            // Persist the most recent request across host instances. Do not hold the workspace lock during the delay.
            await WriteHistoryAsync(mutex, history with { Pending = pending }, cancellationToken);
        }

        await Task.Delay(delay, DebounceClock, cancellationToken);
        await using var active = await AcquireAutomaticAsync(cancellationToken);
        var latest = await ReadHistoryAsync(active, cancellationToken);
        if (!latest.Options.Automatic || latest.Pending != pending) return null;
        var settled = latest with { Pending = null };
        var captured = await CaptureAsync(active, settled, conversation, cancellationToken);
        if (captured == null) await WriteHistoryAsync(active, settled, cancellationToken);
        return captured;
    }

    // Two hosts can finish their debounce at the same instant, especially on a busy machine.
    // Wait only on sharing violations, then re-read the winning request under the lock.
    private async ValueTask<CheckpointLease> AcquireAutomaticAsync(CancellationToken token)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            try { return Acquire(token); }
            catch (IOException ex) when (IsContended(ex.HResult) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }

        static bool IsContended(int code) => code is unchecked((int)0x80070020) or unchecked((int)0x80070021) ||
            OperatingSystem.IsLinux() && code == 11 || OperatingSystem.IsMacOS() && code == 35;
    }

    private async Task<CheckpointInfo?> CaptureAsync(CheckpointLease mutex, History state, ConversationAnchor? conversation,
        CancellationToken token)
    {
        var items = await InventoryAsync(mutex, token);
        var head = Entries(items, state).FirstOrDefault(entry => entry.IsHead);
        Dictionary<string, FileState>? previous = null;
        if (head != null && (conversation == null || conversation == head.Conversation))
        {
            using var archive = mutex.Store.Open(head.Id);
            previous = (await mutex.Store.ReadAsync(archive, head.Id, token)).Files;
        }

        CheckpointInfo? created;
        await using (var lease = guard is null ? null : await guard.QuiesceAsync(workspace, token))
            created = await mutex.Store.SaveIfChangedAsync(AutoLabel, previous, token, conversation: conversation);
        if (created == null) return null;

        var updated = Register(state with { HeadId = head?.Id }, created, automatic: true);
        long size = new FileInfo(Path.Combine(mutex.Directory, created.Id + ".zip")).Length;
        items.Insert(0, (created, size));
        var entries = Entries(items, updated);
        var plan = Plan(updated, entries, reset: false, compact: false, automaticOnly: true);
        // Once the new archive is published, finish recording its metadata and applying its automatic quota.
        await CommitMaintenanceAsync(mutex, updated, entries, plan, CancellationToken.None);
        return created;
    }
}
