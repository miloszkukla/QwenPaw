using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    private const int KeepRevisions = 5;
    private static readonly JsonSerializerOptions HistoryJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private sealed record SavedSkill(string Revision, SkillOrigin Origin, string Markdown, DateTimeOffset CapturedUtc)
    {
        internal SkillRevision Summary => new(Revision, Origin.Source, Origin.Slug, Origin.Version, Origin.Sha256, CapturedUtc);
    }

    private sealed record HistoryFile(
        int Schema, string Scope, string Name, Guid Generation, string? Head, string? Previous, SavedSkill[] Entries);

    private sealed record HistorySnapshot(string? Raw, HistoryFile Data)
    {
        internal string? Token => Raw == null ? null : Digest(Utf8.GetBytes(Raw));
    }

    private string Scope => Digest(Utf8.GetBytes(OperatingSystem.IsWindows() ? workspace.Root.ToUpperInvariant() : workspace.Root));
    private string HistoryRoot => Path.Combine(workspace.Root, ".qwenpaw", "market-v1");
    private static string HistoryPath(string name) => Digest(Utf8.GetBytes(name)) + ".json";

    private static bool ValidOrigin(string name, SkillOrigin? origin) =>
        origin is { Source: not null, Slug: not null, Version: not null, Sha256.Length: 64, Revision.Length: 64 } &&
        ValidHash(origin.Sha256) && ValidHash(origin.Revision) && ValidVersion(origin.Version) &&
        (origin.Source == "local" ? origin.Slug == name : Providers.Contains(origin.Source) && ValidSlug(origin.Source, origin.Slug));

    private static void ValidateSaved(string name, SavedSkill item)
    {
        if (item == null || !ValidOrigin(name, item.Origin) || item.Revision != item.Origin.PackageRevision ||
            item.Markdown is not { Length: > 0 and <= MaxInstructionBytes } || item.CapturedUtc == default ||
            item.Origin.Revision != Digest(Utf8.GetBytes(item.Markdown)) ||
            WorkspaceService.InspectSkillPackage(item.Markdown).Name != name)
            throw new InvalidDataException("A saved package does not match its provenance.");
        string version = ReadVersion(item.Markdown);
        if (version.Length > 0 && !version.Equals(item.Origin.Version, StringComparison.OrdinalIgnoreCase) && CompareVersions(version, item.Origin.Version) != 0)
            throw new InvalidDataException("The saved instructions and version differ.");
    }

    private HistorySnapshot ReadHistory(string name)
    {
        HistorySnapshot Empty() => new(null, new(1, Scope, name, Guid.NewGuid(), null, null, []));
        var directory = new DirectoryInfo(HistoryRoot);
        if (directory.Parent!.LinkTarget != null || directory.LinkTarget != null)
            throw new UnauthorizedAccessException("The market history must be a private, unlinked workspace folder.");
        if (!directory.Exists)
            return Empty();

        var storage = new WorkspaceService(directory.FullName);
        string raw;
        try { raw = storage.ReadTextAsync(HistoryPath(name)).GetAwaiter().GetResult(); }
        catch (FileNotFoundException) { return Empty(); }
        try
        {
            var state = JsonSerializer.Deserialize<HistoryFile>(raw, HistoryJson);
            if (state is not { Schema: 1, Entries.Length: <= KeepRevisions } || state.Scope != Scope ||
                state.Name != name || state.Generation == Guid.Empty ||
                state.Head != null && (state.Head.Length != 64 || !ValidHash(state.Head)) ||
                state.Previous != null && (state.Previous.Length != 64 || !ValidHash(state.Previous)))
                throw new InvalidDataException("Invalid package history identity.");
            var revisions = new HashSet<string>();
            foreach (var item in state.Entries)
            {
                ValidateSaved(name, item);
                if (!revisions.Add(item.Revision))
                    throw new InvalidDataException("Duplicate package history entry.");
            }
            return new(raw, state);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The package history is malformed.", ex);
        }
    }

    private HistorySnapshot CheckHistory(string name, string? activeRevision)
    {
        var history = ReadHistory(name);
        // If a writer exited after saving the previous contents, the old manifest
        // remains authoritative. Never repair it by silently applying pending text.
        if (history.Raw != null && history.Data.Head != activeRevision &&
            !(history.Data.Previous == activeRevision && (activeRevision == null ||
                history.Data.Entries.Any(e => e.Revision == activeRevision))))
            throw new InvalidOperationException("The package metadata changed outside the market. Review the installed files.");
        return history;
    }

    private T UnderLock<T>(Func<T> action)
    {
        using var gate = new Mutex(false, $"QwenPaw.Market.{Scope}", Core.ProfileSynchronization.Scope);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10)))
                throw new IOException("The workspace market is busy.");
        }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    private T SaveBeforeChange<T>(string name, string? previousRevision, string? nextRevision,
        string? token, Func<T> change)
    {
        var history = CheckHistory(name, previousRevision);
        if (history.Token != token)
            throw new InvalidOperationException("The package changed after preview. Review it again.");
        var entries = history.Data.Entries.ToList();
        if (previousRevision != null)
        {
            var origin = workspace.GetSkillOrigin(name);
            if (!ValidOrigin(name, origin) || origin!.PackageRevision != previousRevision)
                throw new InvalidOperationException("The selected package was replaced or removed.");
            string text = workspace.ReadSkill(name);
            if (origin.Revision != Digest(Utf8.GetBytes(text)))
                throw new InvalidOperationException("Locally edited instructions cannot be overwritten.");
            var item = new SavedSkill(previousRevision, origin, text, DateTimeOffset.UtcNow);
            ValidateSaved(name, item);
            entries.RemoveAll(e => e.Revision == previousRevision);
            entries.Insert(0, item);
        }
        entries.RemoveAll(e => e.Revision == nextRevision);
        var state = history.Data with
        {
            Generation = Guid.NewGuid(), Head = nextRevision, Previous = previousRevision,
            Entries = entries.Take(KeepRevisions).ToArray()
        };
        var storage = new WorkspaceService(HistoryRoot);
        string file = HistoryPath(name);
        string raw = JsonSerializer.Serialize(state, HistoryJson);
        if (!storage.WriteIfUnchangedAsync(file, raw, history.Raw).GetAwaiter().GetResult())
            throw new InvalidOperationException("The package backup changed during review.");
        try { return change(); }
        catch
        {
            // Keep the new backup if the manifest changed during a failed mutation.
            if (workspace.GetSkillOrigin(name)?.PackageRevision == previousRevision)
            {
                string prior = history.Raw ?? JsonSerializer.Serialize(history.Data with { Head = previousRevision }, HistoryJson);
                storage.WriteIfUnchangedAsync(file, prior, raw).GetAwaiter().GetResult();
            }
            throw;
        }
    }
}
