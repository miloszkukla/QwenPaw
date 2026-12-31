using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Workspace;

namespace QwenPaw.Creator;

/// <summary>One dedicated Creator store per trusted host account and agent workspace.</summary>
public sealed partial class CreatorService
{
    private readonly WorkspaceService store;
    private readonly WorkspaceService workspace;
    private readonly string? ffmpegPath;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 20,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    public CreatorService(string root, WorkspaceService workspace, string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        this.workspace = workspace;
        string data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        string user = Path.TrimEndingDirectorySeparator(workspace.Root) + Path.DirectorySeparatorChar;
        if (data.StartsWith(user, StringComparison.OrdinalIgnoreCase) || user.StartsWith(data, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a private Creator directory separate from the agent workspace.", nameof(root));
        if (ffmpegPath != null && (!Path.IsPathFullyQualified(ffmpegPath) || !File.Exists(ffmpegPath) ||
            ffmpegPath.Any(char.IsControl)))
            throw new ArgumentException("Choose an installed FFmpeg executable by absolute path.", nameof(ffmpegPath));
        this.ffmpegPath = ffmpegPath;
        store = new WorkspaceService(root);
        store.CreateDirectory("projects");
    }

    private sealed record Loaded(CreatorProject Project, string? Original);
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static bool ValidId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);
    private static string ProjectPath(string id) => ValidId(id) ? $"projects/{id}/project.json" :
        throw new ArgumentException("Choose an existing Creator project.");
    private static string ContentPath(string id, string hash) => $"projects/{id}/revisions/{hash}.json";
    private static string AssetPath(string id, string assetId) => $"projects/{id}/media/{assetId}.bin";
    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Digest(string text) => Digest(Encoding.UTF8.GetBytes(text));

    private static bool ValidFormat(CreatorMode mode, int width, int height) =>
        Enum.IsDefined(mode) && width is >= 128 and <= 3840 && height is >= 128 and <= 3840 &&
        width % 2 == 0 && height % 2 == 0 && width * height <= 3840 * 2160;

    public async Task<CreatorProject> CreateAsync(string name, string goal, CreatorMode mode = CreatorMode.Editing,
        int width = 1280, int height = 720, CancellationToken cancellationToken = default)
    {
        CheckText(name, 160, "name");
        CheckText(goal, 16_000, "goal");
        if (!ValidFormat(mode, width, height))
            throw new ArgumentException("Choose a supported mode and even video dimensions up to 4K.");
        var now = DateTimeOffset.UtcNow;
        var project = new CreatorProject(NewId(), mode, width, height, new(name.Trim(), goal.Trim(), "", [], []),
            [], [], [], now, now);
        return await PublishAsync(new(project, null), project.Content, "Created project", null, cancellationToken);
    }

    public async Task<IReadOnlyList<CreatorSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<CreatorSummary>();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var entry in store.ListFiles("projects").Where(x => x.IsDirectory && ValidId(x.Name)))
        {
            CreatorProject project;
            try { project = await GetAsync(entry.Name, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            list.Add(new(project.Id, project.Name, project.Mode, project.Version, project.Assets.Length,
                project.Proposals.Count(x => x.Status == CreatorDecision.Pending), project.DurationMs, project.UpdatedAt));
        }
        return list.OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).ToArray();
    }

    public async Task<CreatorProject> GetAsync(string projectId, CancellationToken cancellationToken = default) =>
        (await LoadAsync(projectId, cancellationToken).ConfigureAwait(false)).Project;

    private async Task<Loaded> LoadAsync(string id, CancellationToken token)
    {
        string json = await store.ReadTextAsync(ProjectPath(id), token).ConfigureAwait(false);
        var project = JsonSerializer.Deserialize<CreatorProject>(json, Json);
        if (project?.Id != id || !ValidFormat(project.Mode, project.Width, project.Height) ||
            project.Assets is not { Length: <= 256 } || project.Content == null || project.Proposals == null ||
            project.History is not { Length: > 0 } || project.History.Any(x => x == null || x.Digest is not { Length: 64 } ||
            !x.Digest.All(char.IsAsciiHexDigitLower)) ||
            project.History.Where((revision, index) => revision.Version != index + 1).Any() ||
            project.Assets.Any(x => x == null || !ValidId(x.Id) || x.Size is <= 0 or > 32 * 1024 * 1024 ||
                x.Name == null || x.Sha256 is not { Length: 64 } || !x.Sha256.All(char.IsAsciiHexDigitLower)) ||
            project.Assets.Select(x => x.Id).Distinct().Count() != project.Assets.Length ||
            project.Proposals.Any(x => x == null || !ValidId(x.Id) || x.Edit == null ||
                x.BaseVersion < 1 || x.BaseVersion > project.Version) ||
            project.Proposals.Select(x => x.Id).Distinct().Count() != project.Proposals.Length ||
            Digest(JsonSerializer.Serialize(project.Content, Json)) != project.History[^1].Digest)
            throw new InvalidDataException("Creator project data failed its integrity check.");
        CheckContent(project, project.Content);
        return new(project, json);
    }

    private async Task<CreatorProject> SaveAsync(Loaded loaded, CancellationToken token)
    {
        var project = loaded.Project with { UpdatedAt = DateTimeOffset.UtcNow };
        string json = JsonSerializer.Serialize(project, Json);
        if (!await store.WriteIfUnchangedAsync(ProjectPath(project.Id), json, loaded.Original, token).ConfigureAwait(false))
            throw new InvalidOperationException("The project changed. Reload the current version before editing.");
        return project;
    }

    private async Task<CreatorProject> PublishAsync(Loaded loaded, CreatorContent content, string summary,
        int? restoredFrom, CancellationToken token)
    {
        var project = loaded.Project;
        CheckContent(project, content);
        string payload = JsonSerializer.Serialize(content, Json);
        string digest = Digest(payload);
        string path = ContentPath(project.Id, digest);
        if (!await store.WriteIfUnchangedAsync(path, payload, null, token).ConfigureAwait(false) &&
            await store.ReadTextAsync(path, token).ConfigureAwait(false) != payload)
            throw new InvalidDataException("A previous Creator revision failed its integrity check.");
        var now = DateTimeOffset.UtcNow;
        int next = project.History.Length == 0 ? 1 : checked(project.Version + 1);
        CreatorRevision revision = new(next, summary.Trim(), digest, now, restoredFrom);
        var updated = project with
        {
            Content = content,
            History = [.. project.History, revision],
            Proposals = project.Proposals.Select(p => p.Status == CreatorDecision.Pending
                ? p with { Status = CreatorDecision.Superseded, ReviewedAt = now } : p).ToArray()
        };
        return await SaveAsync(loaded with { Project = updated }, token).ConfigureAwait(false);
    }

    public async Task<CreatorContent> GetRevisionAsync(string projectId, int version,
        CancellationToken cancellationToken = default)
    {
        var project = await GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        return await ReadRevisionAsync(project, version, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CreatorContent> ReadRevisionAsync(CreatorProject project, int version, CancellationToken token)
    {
        var revision = project.History.SingleOrDefault(x => x.Version == version)
            ?? throw new ArgumentException("Unknown project version.");
        string payload = await store.ReadTextAsync(ContentPath(project.Id, revision.Digest), token).ConfigureAwait(false);
        if (Digest(payload) != revision.Digest)
            throw new InvalidDataException("This Creator revision failed its integrity check.");
        var content = JsonSerializer.Deserialize<CreatorContent>(payload, Json)
            ?? throw new InvalidDataException("Missing Creator revision.");
        CheckContent(project, content);
        return content;
    }
}
