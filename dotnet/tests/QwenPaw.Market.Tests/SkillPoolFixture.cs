using System.Security.Cryptography;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public abstract class SkillPoolFixture : MarketFixture
{
    protected string Profile => LocalPath("profile");
    protected string CatalogRoot => Path.Combine(Profile, ".qwenpaw", "skill-pool-v1");
    protected SkillPool Pool { get; }

    protected SkillPoolFixture() => Pool = new SkillPool(Profile);

    protected SkillPoolTarget Agent(string id, WorkspaceSecurityOptions? security = null)
    {
        var path = Path.Combine(Profile, "workspaces", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
        return new(id, new WorkspaceService(path, false, security));
    }

    protected SkillPoolReview Publish(string version = "1.0", string body = "Read the notes.", string? previous = null)
    {
        var draft = Pool.PreviewSave(Instructions(version, body), previous);
        var item = Pool.Save(draft);
        Assert.Equal(draft.Revision, item.Revision);
        return Pool.Inspect(item.Name);
    }

    protected static InstalledSkill Installed(SkillPoolTarget agent, string name = "notebook") =>
        Assert.Single(new SkillMarket(agent.Workspace).ListInstalled(), item => item.Name == name);

    protected static string Descriptor(SkillPoolTarget agent, string name = "notebook") =>
        Path.Combine(agent.Workspace.Root, "skills", name, "SKILL.md");
}
