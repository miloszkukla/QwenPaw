using System.Text.Json;
using QwenPaw.Creator;
using QwenPaw.Data;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal sealed partial class ApplicationInventory
{
    private readonly Dictionary<(string Agent, string Dataset), string> _data = [];
    private readonly HashSet<(string Agent, string Project)> _projects = [];
    internal int CreatorProjects => _projects.Count;
    internal int DataSets => _data.Count;
    internal int AnalysisResults { get; private set; }
    internal int Loops { get; private set; }
    internal int KanbanCards { get; private set; }

    internal void ValidateFiles(Stage stage, string agent, CancellationToken token)
    {
        try
        {
            var owner = Transfer.Hash(agent);
            var creator = Path.Combine(stage.Content, "creator", owner);
            if (Directory.Exists(creator))
                ValidateCreator(stage, agent, creator, token).GetAwaiter().GetResult();

            var analysis = Path.Combine(stage.Content, "analysis");
            var directory = Path.Combine(analysis, "agent-" + owner);
            if (Directory.Exists(directory))
                ValidateAnalysis(analysis, agent, directory, token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is DataAnalysisException or ArgumentException or JsonException or
            InvalidOperationException or FileNotFoundException or DirectoryNotFoundException or
            UnauthorizedAccessException or NullReferenceException)
        {
            throw new InvalidDataException("A Creator project or analysis snapshot failed validation.", ex);
        }
    }

    private async Task ValidateCreator(Stage stage, string agent, string root, CancellationToken token)
    {
        var projects = Path.Combine(root, "projects");
        if (!Directory.Exists(projects)) throw new InvalidDataException("Missing Creator project directory.");
        var workspace = new WorkspaceService(Path.Combine(stage.Scratch, "creator-validation"));
        var creator = new CreatorService(root, workspace);
        foreach (var directory in Directory.EnumerateDirectories(projects))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory);
            var project = await creator.GetAsync(id, token).ConfigureAwait(false);
            if (project.Assets.Sum(a => a.Size) > 512L * 1024 * 1024)
                throw new InvalidDataException("Creator media exceeds the project limit.");
            var expected = new HashSet<string>(StringComparer.Ordinal) { "project.json" };
            foreach (var asset in project.Assets)
            {
                if (!WorkspaceService.IsSafePackageSegment(asset.Name))
                    throw new InvalidDataException("Invalid Creator source name.");
                expected.Add($"media/{asset.Id}.bin");
                await creator.ReadAssetAsync(id, asset.Id, token).ConfigureAwait(false);
            }
            foreach (var revision in project.History)
            {
                if (!expected.Add($"revisions/{revision.Digest}.json")) continue;
                await creator.GetRevisionAsync(id, revision.Version, token).ConfigureAwait(false);
            }
            foreach (var proposal in project.Proposals)
                await creator.GetReviewAsync(id, proposal.Id, token).ConfigureAwait(false);

            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/'));
            if (!expected.SetEquals(files))
                throw new InvalidDataException("Creator project files do not match the project index.");
            _projects.Add((agent, id));
        }
    }

    private async Task ValidateAnalysis(string root, string agent, string directory, CancellationToken token)
    {
        var workspace = new DataWorkspace(root, agent);
        var datasets = Directory.EnumerateDirectories(directory).Take(65).ToArray();
        if (datasets.Length > 64) throw new InvalidDataException("Too many analysis snapshots.");
        foreach (var folder in datasets)
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileName(folder)[8..];
            await workspace.ValidateAsync(id, token).ConfigureAwait(false);
            // The public query methods acquire a persistent workspace lock. Read the validated envelope
            // directly in the private stage so a verification pass cannot add runtime files to the archive.
            var bytes = await File.ReadAllBytesAsync(Path.Combine(folder, "schema.qpd"), token).ConfigureAwait(false);
            using var index = JsonDocument.Parse(bytes.AsMemory(32));
            var revision = index.RootElement.GetProperty("info").GetProperty("revision").GetString();
            _data.Add((agent, id), revision ?? throw new InvalidDataException("Missing analysis revision."));
            AnalysisResults += Directory.EnumerateFiles(folder, "*.qpr").Count();
        }
    }
}
