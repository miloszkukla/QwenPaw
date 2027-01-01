using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Market;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed class SharedSkillReview
{
    internal SharedSkillReview(SkillPoolSync plan, string fingerprint) => (Plan, Fingerprint) = (plan, fingerprint);
    internal SkillPoolSync Plan { get; }
    public string Fingerprint { get; }
    public SkillPoolReview Source => Plan.Source;
    public IReadOnlyList<SkillPoolResult> Targets => Plan.Targets;
}

public sealed partial class PawHost
{
    public SkillPool SharedSkills => new(Root);

    public static async Task<SkillPoolReview> ReadPoolFileAsync(SkillPool pool, string path,
        string? revision, CancellationToken token)
    {
        bool zip = Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);
        if (!zip && !Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a Markdown instruction file or a ZIP package.");
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Length < 1 || file.Length > (zip ? 8 * 1024 * 1024 : 256 * 1024))
            throw new InvalidDataException("Choose a local file up to 256 KiB for Markdown or 8 MiB for ZIP.");
        await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        var bytes = new byte[file.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (input.ReadByte() >= 0) throw new IOException("The file changed while reading.");
        return zip ? pool.PreviewArchive(bytes, revision) :
            pool.PreviewSave(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'), revision);
    }

    public SharedSkillReview ReviewDistribution(string skill, IReadOnlyList<string> targets, CancellationToken token = default)
    {
        if (targets.Count is < 1 or > SkillPool.MaximumTargets) throw new ArgumentException("Choose 1 to 64 agents.");
        var pool = SharedSkills;
        var ids = targets.ToArray();
        using var leases = AcquireTargets(ids, false);
        var plan = pool.PreviewSync(pool.Inspect(skill), ids.Select(id => new SkillPoolTarget(id, Workspace(id))), token);
        return new(plan, DistributionFingerprint(plan));
    }

    public IReadOnlyList<SkillPoolResult> Distribute(SharedSkillReview review, CancellationToken token = default)
    {
        using var leases = AcquireTargets(review.Targets.Select(t => t.AgentId), true);
        var pool = SharedSkills;
        var current = pool.PreviewSync(review.Source,
            review.Targets.Select(t => new SkillPoolTarget(t.AgentId, Workspace(t.AgentId))), token);
        if (review.Fingerprint != DistributionFingerprint(current))
            throw new InvalidOperationException("The selected agents or workspaces changed. Review the distribution again.");
        return pool.Sync(current, token);
    }

    private string DistributionFingerprint(SkillPoolSync plan)
    {
        var agents = plan.Targets.OrderBy(t => t.AgentId, StringComparer.Ordinal)
            .Select(t => new { t.AgentId, Scope = Store.VariableScope(t.AgentId), Policy = Store.Setting("security:" + t.AgentId) });
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { plan.Fingerprint, agents })));
    }

    private sealed class TargetLeases : List<IDisposable>, IDisposable
    {
        public void Dispose()
        {
            foreach (var lease in this) lease.Dispose();
        }
    }

    private TargetLeases AcquireTargets(IEnumerable<string> agents, bool exclusive)
    {
        var leases = new TargetLeases();
        try
        {
            foreach (var id in agents.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                ValidateId(id);
                leases.Add(WorkspaceLease.Acquire(Root, id, exclusive));
                Agent(id);
            }
            return leases;
        }
        catch
        {
            leases.Dispose();
            throw;
        }
    }
}
