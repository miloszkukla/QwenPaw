using System.Globalization;

namespace QwenPaw.Checkpoints;

public sealed partial class WorkspaceCheckpoints
{
    private static async Task<List<(CheckpointInfo Info, long Bytes)>> InventoryAsync(
        CheckpointLease mutex, CancellationToken token)
    {
        var items = new List<(CheckpointInfo Info, long Bytes)>();
        foreach (var file in Directory.EnumerateFiles(mutex.Directory, "*.zip"))
        {
            token.ThrowIfCancellationRequested();
            string id = Path.GetFileNameWithoutExtension(file);
            if (!CheckpointArchive.IsDigest(id) || Path.GetFileName(file) != id + ".zip") continue;
            using var archive = mutex.Store.Open(id);
            var info = (await mutex.Store.ReadAsync(archive, id, token)).Describe(id);
            items.Add((info, new FileInfo(file).Length));
        }
        items.Sort((left, right) =>
        {
            int byTime = right.Info.CreatedUtc.CompareTo(left.Info.CreatedUtc);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Info.Id, right.Info.Id);
        });
        return items;
    }

    private static CheckpointTimelineEntry[] Entries(List<(CheckpointInfo Info, long Bytes)> items, History history)
    {
        var ids = items.Select(item => item.Info.Id).ToHashSet(StringComparer.Ordinal);
        string? head = history.HeadId != null && ids.Contains(history.HeadId)
            ? history.HeadId : items.FirstOrDefault().Info?.Id;
        var entries = new CheckpointTimelineEntry[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var (info, size) = items[i];
            var kind = info.IsPreRestore ? CheckpointKind.PreRestore :
                history.AutomaticIds.Contains(info.Id) && info.Name == AutoLabel ? CheckpointKind.Automatic : CheckpointKind.Manual;
            // Earlier versions stored no lineage. Fall back to chronological order for those archives.
            string? parent = history.Parents.TryGetValue(info.Id, out var savedParent)
                ? ids.Contains(savedParent) ? savedParent : null
                : i + 1 < items.Count ? items[i + 1].Info.Id : null;
            entries[i] = new(info.Id, info.Name, info.CreatedUtc, info.FileCount, info.IsPreRestore,
                i + 1, kind, info.Id == head, parent, size) { Conversation = info.Conversation };
        }
        return entries;
    }

    public async Task<IReadOnlyList<CheckpointTimelineEntry>> TimelineAsync(int limit = 20,
        CancellationToken cancellationToken = default)
    {
        await using var mutex = Acquire(cancellationToken);
        var history = await ReadHistoryAsync(mutex, cancellationToken);
        var items = await InventoryAsync(mutex, cancellationToken);
        return Entries(items, history).Take(Math.Clamp(limit, 1, 200)).ToArray();
    }

    /// <summary>Resolve a target inside this session only. Ambiguous names and ID prefixes are rejected.</summary>
    public async Task<CheckpointInfo> ResolveTargetAsync(string target, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        target = target.Trim();
        await using var mutex = Acquire(cancellationToken);
        string lower = target.ToLowerInvariant();
        if (CheckpointArchive.IsDigest(lower))
        {
            using var archive = mutex.Store.Open(lower);
            return (await mutex.Store.ReadAsync(archive, lower, cancellationToken)).Describe(lower);
        }

        var history = await ReadHistoryAsync(mutex, cancellationToken);
        var entries = Entries(await InventoryAsync(mutex, cancellationToken), history);
        bool hash = target.StartsWith('#');
        string number = hash ? target[1..] : target;
        if ((hash || number.Length < 7) && number.Length > 0 && number.All(char.IsAsciiDigit))
        {
            if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                index >= 1 && index <= entries.Length) return entries[index - 1].Info;
            throw new ArgumentOutOfRangeException(nameof(target), "The checkpoint index is outside this session's timeline.");
        }

        bool prefix = target.Length is >= 7 and < 64 && target.All(char.IsAsciiHexDigit);
        var matches = entries.Where(item => item.Name == target ||
            (prefix && item.Id.StartsWith(lower, StringComparison.Ordinal)) || (target == "HEAD" && item.IsHead))
            .Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0].Info,
            0 => throw new FileNotFoundException("No matching checkpoint in this workspace and session."),
            _ => throw new InvalidOperationException("The checkpoint target is ambiguous. Use a complete ID.")
        };
    }

    /// <summary>Pin selectors such as #1 to a full ID before showing changes to the user.</summary>
    public async Task<CheckpointRestorePreview> PreviewRestoreAsync(string target, CancellationToken cancellationToken = default)
    {
        var info = await ResolveTargetAsync(target, cancellationToken);
        return new(info, await DiffAsync(info.Id, cancellationToken: cancellationToken));
    }

    public Task<CheckpointInfo> RestoreSelectedAsync(CheckpointRestorePreview preview, IEnumerable<string> selectedPaths,
        bool allowDeletes = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(preview.Target);
        ArgumentNullException.ThrowIfNull(preview.Changes);
        ArgumentNullException.ThrowIfNull(selectedPaths);
        cancellationToken.ThrowIfCancellationRequested();
        var changes = preview.Changes.ToDictionary(change => change.Path, StringComparer.Ordinal);
        var selected = new List<FileChange>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string input in selectedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(input);
            var path = input.Replace('\\', '/');
            WorkspaceFiles.Validate(path);
            if (!changes.TryGetValue(path, out var change) || !seen.Add(path.Normalize()))
                throw new ArgumentException("Select distinct changed paths from the preview.", nameof(selectedPaths));
            if (change.Before == null && !allowDeletes)
                throw new InvalidOperationException("Restoring a file added after the snapshot requires explicit deletion approval.");
            selected.Add(change);
        }
        return RestoreAsync(preview.Target.Id, selected, cancellationToken);
    }
}
