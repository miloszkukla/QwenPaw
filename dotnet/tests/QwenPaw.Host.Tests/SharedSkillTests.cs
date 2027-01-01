using System.Text;
using QwenPaw.Market;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private const string SharedInstructions =
        "---\nname: invoices\ndescription: Check rows\nversion: 1.0.0\n---\nReview the invoice.\n";

    private SharedSkillReview ReviewSharedSkill()
    {
        _host.SaveAgent(_host.CurrentAgent with { Id = "spare", Name = "Spare" }, create: true);
        var pool = _host.SharedSkills;
        pool.Save(pool.PreviewSave(SharedInstructions));
        return _host.ReviewDistribution("invoices", ["spare"], Token);
    }

    [Fact]
    public async Task SharedSkillReviewCanBeAppliedByAnotherHostOnlyWhenSelectedTargetsAreIdle()
    {
        var review = ReviewSharedSkill();
        Assert.Equal(SkillPoolStatus.Install, Assert.Single(review.Targets).Status);
        await using var owner = new PawHost(_root.FullName, _loop);
        Assert.Equal(review.Fingerprint, owner.ReviewDistribution("invoices", ["spare"], Token).Fingerprint);
        using (WorkspaceLease.Acquire(_host.Root, "spare"))
            Assert.Throws<InvalidOperationException>(() => owner.Distribute(review, Token));
        Assert.DoesNotContain(_host.Workspace("spare").ListSkills(), s => s.Name == "invoices");
        Assert.Equal(SkillPoolStatus.Installed, Assert.Single(owner.Distribute(review, Token)).Status);
        Assert.False(Assert.Single(_host.Workspace("spare").ListSkills(), s => s.Name == "invoices").Enabled);
        Assert.DoesNotContain(_host.Workspace("default").ListSkills(), s => s.Name == "invoices");
        Assert.Throws<InvalidOperationException>(() => owner.Distribute(review, Token));
    }

    [Fact]
    public async Task SharedSkillReviewCannotAuthorizeAnAgentWithAReusedId()
    {
        var review = ReviewSharedSkill();
        var original = _host.Agent("spare");
        await _host.DeleteAgentAsync("spare");
        _host.SaveAgent(original, create: true);
        Assert.NotEqual(review.Fingerprint, _host.ReviewDistribution("invoices", ["spare"], Token).Fingerprint);
        Assert.Throws<InvalidOperationException>(() => _host.Distribute(review, Token));
        Assert.DoesNotContain(_host.Workspace("spare").ListSkills(), s => s.Name == "invoices");
    }

    [Fact]
    public void SharedSkillReviewExpiresWhenWorkspacePolicyChanges()
    {
        var review = ReviewSharedSkill();
        _host.SaveSecurity("spare", new(ProtectedPaths: ["notes/private"]));
        Assert.Throws<InvalidOperationException>(() => _host.Distribute(review, Token));
        Assert.DoesNotContain(_host.Workspace("spare").ListSkills(), s => s.Name == "invoices");
    }

    [Fact]
    public async Task SharedSkillFileReviewAcceptsUtf8WithBomAndRejectsInvalidOrOversizedText()
    {
        var path = Path.Combine(_root.FullName, "SKILL.md");
        var pool = _host.SharedSkills;
        await File.WriteAllTextAsync(path, SharedInstructions, new UTF8Encoding(true), Token);
        var draft = await PawHost.ReadPoolFileAsync(pool, path, null, Token);
        Assert.Equal("invoices", draft.Name);
        Assert.DoesNotContain('\uFEFF', draft.Markdown);
        await File.WriteAllBytesAsync(path, [0x80], Token);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => PawHost.ReadPoolFileAsync(pool, path, null, Token));
        await File.WriteAllBytesAsync(path, new byte[256 * 1024 + 1], Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => PawHost.ReadPoolFileAsync(pool, path, null, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => PawHost.ReadPoolFileAsync(pool, path + ".html", null, Token));
        Assert.Empty(pool.List());
    }
}
