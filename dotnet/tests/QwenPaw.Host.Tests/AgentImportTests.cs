using QwenPaw.AgentImport;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private static AgentSource MiniSource(ImportProvider provider)
    {
        var root = Path.GetFullPath("../../../../../../tests/fixtures/portability", AppContext.BaseDirectory);
        return provider == ImportProvider.Codex ? new(provider, Path.Combine(root, "codex-mini")) :
            new(provider, Path.Combine(root, "qoder-mini"), Path.Combine(root, "qoder-user-data-mini"));
    }

    [Theory]
    [InlineData(ImportProvider.Codex)]
    [InlineData(ImportProvider.Qoder)]
    public async Task ImportedAgentHistoryIsArchivedAndCanOnlyRecallItsOwnDialogue(ImportProvider provider)
    {
        var source = MiniSource(provider);
        var importer = new AgentImporter(_host.Store);
        var review = importer.Preview(source, "default", Token);
        var item = Assert.Single(review.Assets, a => a.Kind == ImportKind.Conversation);
        var receipt = importer.Apply(source, "default", review.Fingerprint, [item.Key], Token);
        Assert.Empty(receipt.DraftKeys);
        var original = _host.Chat(Assert.Single(receipt.ChatIds));
        Assert.True(original.Archived);
        Assert.True(original.ImportedDialogue);
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.Start(original.Id, "before restore"));
        var chat = await _host.ArchiveConversationAsync(original.Id, false);
        var local = _host.CreateChat("default");
        _host.Store.Append(local.Id, new(Role.User, "OtherFixtureChat"));
        var recall = new RecallHistory(_host.Store, local, new(AllowCrossAgentRecall: true));
        Assert.DoesNotContain(chat.Id, recall.Read(new("sessions", AllAgents: true), Token).Text);
        var last = _host.Store.History(chat.Id).Last();
        var fork = _host.Store.Fork(chat.Id, last.Id, "Fork");
        Assert.True(fork.ImportedDialogue);
        var forbidden = new ToolBinding(new("fixture", "Unavailable", "{}"),
            (_, _) => throw new InvalidOperationException("No external calls."));
        foreach (var target in new[] { chat, fork })
        {
            var run = _host.Runtime.Start(target.Id, "Continue", options: new() { ScopedTools = [forbidden] });
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            Assert.Equal("recall_history", Assert.Single(_loop.Tools).Name);
            Assert.Null(_loop.Fallback);
            Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("OtherFixtureChat", StringComparison.Ordinal));
            var isolated = new RecallHistory(_host.Store, target, new(AllowCrossAgentRecall: true));
            Assert.DoesNotContain(local.Id, isolated.Read(new("sessions"), Token).Text);
            Assert.Throws<UnauthorizedAccessException>(() => isolated.Read(new("sessions", AllAgents: true), Token));
            await _host.Runtime.Start(target.Id, "Plain", options: new(EnableTools: false)).Completion.WaitAsync(Token);
            Assert.Empty(_loop.Tools);
        }
    }

    [Fact]
    public async Task ImportedAgentDraftsAreRemovedWithTheirOriginalOwner()
    {
        var owner = new AgentProfile("temporary", "Temporary", "", "codex");
        _host.SaveAgent(owner, create: true);
        var source = MiniSource(ImportProvider.Codex);
        var importer = new AgentImporter(_host.Store);
        var preview = importer.Preview(source, owner.Id, Token);
        var item = Assert.Single(preview.Assets, a => a.Kind == ImportKind.Skill);
        importer.Apply(source, owner.Id, preview.Fingerprint, [item.Key], Token);
        Assert.False(Assert.Single(importer.Drafts(owner.Id)).Draft.Enabled);
        var key = "agent-import:drafts:" + _host.Store.Setting("variable-scope:" + owner.Id);
        Assert.NotNull(_host.Store.Setting(key));
        await _host.DeleteAgentAsync(owner.Id);
        Assert.Null(_host.Store.Setting(key));
        _host.SaveAgent(owner, create: true);
        Assert.Empty(importer.Drafts(owner.Id));
        Assert.Throws<InvalidOperationException>(() => importer.Apply(source, owner.Id, preview.Fingerprint, [item.Key], Token));
    }
}
