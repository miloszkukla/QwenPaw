using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.AgentImport.Tests;

public sealed class AgentImporterTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-agent-import-");
    private readonly PawStore _store;
    private readonly AgentImporter _importer;
    private readonly AgentSource _source;
    private string Profile => Path.Combine(_root.FullName, "destination");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public AgentImporterTests()
    {
        _store = new(Profile);
        _store.SaveProvider(new("test", "Synthetic", ProviderKind.OpenAI, "https://offline.invalid", "placeholder"));
        _store.SaveAgent(new("one", "One", "Unchanged", "test", ToolsEnabled: false));
        _store.SaveAgent(new("two", "Two", "Isolated", "test", ToolsEnabled: false));
        _importer = new(_store);
        _source = new(ImportProvider.Codex, _root.CreateSubdirectory("source").FullName);
    }

    private string Write(string path, string content)
    {
        string file = Path.Combine(_source.Home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private string Dialogue(string id = "topic", string message = "Visible") =>
        Write($"sessions/rollout-{id}.jsonl", $$$"""
            {"type":"session_meta","payload":{"id":"{{{id}}}","source":"cli"}}
            {"type":"event_msg","payload":{"type":"user_message","message":"{{{message}}}"}}
            {"type":"response_item","payload":{"type":"message","role":"developer","content":[{"type":"input_text","text":"HIDDEN"}]}}
            {"type":"response_item","payload":{"type":"function_call","name":"shell","arguments":"HIDDEN"}}
            {"type":"response_item","payload":{"type":"function_call_output","output":"HIDDEN"}}
            {"type":"event_msg","payload":{"type":"agent_reasoning","text":"HIDDEN"}}
            {"type":"event_msg","payload":{"type":"agent_message","message":"Reviewed"}}
            """);

    [Theory]
    [InlineData(ImportProvider.Codex, "Codex", 1, 0)]
    [InlineData(ImportProvider.Qoder, "Qoder", 2, 1)]
    public void TrackedMiniaturesProduceArchivedChatsAndInertDrafts(ImportProvider provider,
        string name, int mcp, int schedules)
    {
        var root = Path.GetFullPath("../../../../../../tests/fixtures/portability", AppContext.BaseDirectory);
        var source = new AgentSource(provider, Path.Combine(root, name.ToLowerInvariant() + "-mini"),
            provider == ImportProvider.Qoder ? Path.Combine(root, "qoder-user-data-mini") : null);
        var preview = _importer.Preview(source, "one", Token);
        var chat = Assert.Single(preview.Assets, x => x.Kind == ImportKind.Conversation);
        Assert.Equal($"Continue the {name} fixture", chat.Name);
        Assert.Equal(2, chat.MessageCount);
        Assert.Single(preview.Assets, x => x.Kind == ImportKind.Skill);
        Assert.Single(preview.Assets, x => x.Kind == ImportKind.Memory);
        Assert.Single(preview.Assets, x => x.Kind == ImportKind.Plugin);
        Assert.Single(preview.Assets, x => x.Kind == ImportKind.Marketplace);
        Assert.Equal(mcp, preview.Assets.Count(x => x.Kind == ImportKind.Mcp));
        Assert.Equal(schedules, preview.Assets.Count(x => x.Kind == ImportKind.Schedule));
        Assert.True(Guid.TryParseExact(_store.Setting("variable-scope:one"), "N", out _));
        Assert.Empty(_importer.Drafts("one"));
        var result = _importer.Apply(source, "one", preview.Fingerprint, preview.Assets.Select(x => x.Key).ToArray(), Token);
        Assert.Equal(chat.Key, Assert.Single(result.ChatIds));
        Assert.Equal(2, result.Messages);
        Assert.Empty(_store.Chats("one"));
        var archived = Assert.Single(_store.Chats("one", true));
        Assert.True(archived.Archived);
        Assert.Equal(new[] { $"Continue the {name} fixture", $"{name} fixture complete" },
            _store.History(archived.Id).Select(x => x.Text));
        Assert.Equal(preview.Assets.Length - 1, result.DraftKeys.Length);
        using var reopen = new PawStore(Profile);
        var drafts = new AgentImporter(reopen).Drafts("one");
        Assert.Equal(result.DraftKeys.Length, drafts.Length);
        Assert.All(drafts, saved =>
        {
            Assert.False(saved.Draft.Enabled);
            if (saved.Draft.Kind is ImportKind.Mcp or ImportKind.Plugin or ImportKind.Marketplace)
                Assert.Empty(saved.Draft.Content);
        });
        Assert.Empty(reopen.Runs());
        Assert.Null(reopen.Setting("mcp:one"));
        Assert.Null(reopen.Setting("scheduling-tools:one"));
        Assert.All(reopen.Agents(), x => Assert.False(x.ToolsEnabled || x.ShellEnabled));
        Assert.Empty(_importer.Drafts("two"));
        Assert.False(_importer.DiscardDraft("two", drafts[0].Key));
        Assert.True(_importer.DiscardDraft("one", drafts[0].Key));
        Assert.DoesNotContain(_importer.Drafts("one"), x => x.Key == drafts[0].Key);
    }

    [Fact]
    public void ExplicitSelectionStripsToolsAndUnchosenAssetsAndSkipsExistingWithoutOverwriting()
    {
        Dialogue();
        Dialogue("other");
        Write("skills/selected/SKILL.md", "# Selected\nReview before use.");
        Write("memories/MEMORY.md", "Never selected.");
        var preview = _importer.Preview(_source, "one", Token);
        var chat = Assert.Single(preview.Assets, a => a.SourceId == "topic");
        var skill = Assert.Single(preview.Assets, a => a.Kind == ImportKind.Skill);
        string[] selected = [chat.Key, skill.Key];
        Assert.Equal(2, chat.OmittedTools);
        Assert.DoesNotContain("HIDDEN", JsonSerializer.Serialize(preview));
        var result = _importer.Apply(_source, "one", preview.Fingerprint, selected, Token);
        Assert.Equal(2, result.Messages);
        Assert.Equal(chat.Key, Assert.Single(result.ChatIds));
        Assert.Equal(skill.Key, Assert.Single(result.DraftKeys));
        var history = _store.History(chat.Key);
        Assert.Equal(new[] { Role.User, Role.Assistant }, history.Select(m => m.Role));
        Assert.Equal(new[] { "Visible", "Reviewed" }, history.Select(m => m.Text));
        Assert.All(history, m =>
        {
            Assert.Null(m.ToolCalls);
            Assert.Null(m.ToolCallId);
            Assert.Null(m.ToolName);
            Assert.Null(m.Attachments);
            Assert.Null(m.Reasoning);
        });
        _store.SaveChat(_store.GetChat(chat.Key)! with { Name = "Renamed" });
        var retry = _importer.Apply(_source, "one", preview.Fingerprint, selected, Token);
        Assert.Equal(selected.Order(), retry.SkippedKeys.Order());
        Assert.Empty(retry.ChatIds);
        Assert.Empty(retry.DraftKeys);
        Assert.Equal("Renamed", Assert.Single(_store.Chats("one", true)).Name);
        Assert.Single(_importer.Drafts("one"));
        Dialogue(message: "Changed");
        var changed = _importer.Preview(_source, "one", Token);
        Assert.Equal(2, changed.Assets.Count(a => a.Existing));
        Assert.Single(_importer.Apply(_source, "one", changed.Fingerprint, [chat.Key], Token).SkippedKeys);
        Assert.Equal("Visible", _store.History(chat.Key)[0].Text);
        _store.DeleteChat(chat.Key);
        Assert.Single(_importer.Apply(_source, "one", changed.Fingerprint, [chat.Key], Token).ChatIds);
        Assert.Equal("Changed", _store.History(chat.Key)[0].Text);
    }

    [Fact]
    public void StaleSnapshotsAndInvalidOrCrossAgentSelectionsNeverPublish()
    {
        var file = Dialogue();
        var preview = _importer.Preview(_source, "one", Token);
        string key = Assert.Single(preview.Assets).Key;
        Assert.Throws<ArgumentException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [], Token));
        Assert.Throws<ArgumentException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key, key], Token));
        Assert.Throws<ArgumentException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key, "unknown"], Token));
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "two", preview.Fingerprint, [key], Token));
        var copy = _root.CreateSubdirectory("copy");
        copy.CreateSubdirectory("sessions");
        File.Copy(file, Path.Combine(copy.FullName, "sessions", Path.GetFileName(file)));
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source with { Home = copy.FullName },
            "one", preview.Fingerprint, [key], Token));
        var stamp = File.GetLastWriteTimeUtc(file);
        Dialogue(message: "Changed");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key], Token));
        Dialogue();
        Write("archived_sessions/extra.jsonl", File.ReadAllText(file));
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key], Token));
        Assert.Empty(_store.Chats("one", true));
        Assert.Empty(_store.Chats("two", true));
        Assert.True(Guid.TryParseExact(_store.Setting("variable-scope:one"), "N", out _));
        Assert.Empty(_importer.Drafts("one"));
    }

    [Fact]
    public void IndependentStoreHandlesSerializeAndAgentRecreationCannotAdoptDrafts()
    {
        Dialogue();
        Write("memories/MEMORY.md", "Private draft.");
        var preview = _importer.Preview(_source, "one", Token);
        string[] keys = preview.Assets.Select(a => a.Key).ToArray();
        using var second = new PawStore(Profile);
        var receipts = new ImportReceipt[2];
        Parallel.For(0, 2, i => receipts[i] = new AgentImporter(i == 0 ? _store : second)
            .Apply(_source, "one", preview.Fingerprint, keys, Token));
        Assert.Equal(1, receipts.Sum(r => r.ChatIds.Length));
        Assert.Equal(1, receipts.Sum(r => r.DraftKeys.Length));
        Assert.Equal(2, receipts.Sum(r => r.SkippedKeys.Length));
        var next = _importer.Preview(_source, "two", Token);
        Assert.DoesNotContain(next.Assets, x => keys.Contains(x.Key) || x.Existing);
        _importer.Apply(_source, "two", next.Fingerprint, next.Assets.Select(a => a.Key).ToArray(), Token);
        var owner = _store.Agents().Single(a => a.Id == "one");
        var originalScope = _store.Setting("variable-scope:one");
        Assert.NotNull(_store.Setting("agent-import:drafts:" + originalScope));
        AgentImporter.CoordinateAgentChange("one", () =>
        {
            _store.DeleteAgent("one");
            _store.SaveAgent(owner);
        }, Token);
        Assert.Null(_store.Setting("agent-import:drafts:" + originalScope));
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, keys, Token));
        var after = _importer.Preview(_source, "one", Token);
        Assert.NotEqual(preview.Fingerprint, after.Fingerprint);
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, keys, Token));
        Assert.Empty(_store.Chats("one", true));
        Assert.Empty(_importer.Drafts("one"));
        Assert.Single(_importer.Drafts("two"));
        Assert.Single(_store.Chats("two", true));
    }

    [Fact]
    public void CancellationAndAnExistingForeignIdentityFailClosed()
    {
        Dialogue();
        var preview = _importer.Preview(_source, "one", Token);
        var key = Assert.Single(preview.Assets).Key;
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => _importer.Preview(_source, "one", stop.Token));
        Assert.Throws<OperationCanceledException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key], stop.Token));
        _store.SaveChat(ChatSpec.Create("two") with { Id = key });
        Assert.Throws<InvalidDataException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key], Token));
        Assert.Empty(_store.Chats("one", true));
        Assert.Equal("two", _store.GetChat(key)!.AgentId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StorageFailureNeverLeavesPartialDialogueAndCanBeRetried(bool failMessages)
    {
        Dialogue();
        Write("memories/MEMORY.md", "Retained on retry.");
        var preview = _importer.Preview(_source, "one", Token);
        var keys = preview.Assets.Select(a => a.Key).ToArray();
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Profile, "qwenpaw.db"), Pooling = false
        }.ToString());
        db.Open();
        using var fault = db.CreateCommand();
        string on = failMessages ? "messages WHEN NEW.message_id LIKE '%-2'" :
            "settings WHEN NEW.key LIKE 'agent-import:drafts:%'";
        fault.CommandText = $"CREATE TRIGGER fail_write BEFORE INSERT ON {on} BEGIN SELECT RAISE(ABORT,'test'); END;";
        fault.ExecuteNonQuery();
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, keys, Token));
        var stored = _store.Chats("one", true);
        if (failMessages) Assert.Empty(stored);
        else Assert.Equal(2, _store.History(Assert.Single(stored).Id).Count);
        Assert.Empty(_importer.Drafts("one"));
        fault.CommandText = "DROP TRIGGER fail_write";
        fault.ExecuteNonQuery();
        var retry = _importer.Apply(_source, "one", preview.Fingerprint, keys, Token);
        Assert.Equal(failMessages ? 2 : 0, retry.Messages);
        Assert.Single(retry.DraftKeys);
        Assert.Equal(2, _store.History(Assert.Single(_store.Chats("one", true)).Id).Count);
    }

    [Fact]
    public void ReplacingAReviewedFileWithALinkCannotImportItsTarget()
    {
        if (OperatingSystem.IsWindows()) return;
        string original = Dialogue();
        var preview = _importer.Preview(_source, "one", Token);
        var key = Assert.Single(preview.Assets).Key;
        string elsewhere = Path.Combine(_root.FullName, "copy.jsonl");
        File.Move(original, elsewhere);
        File.CreateSymbolicLink(original, elsewhere);
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", preview.Fingerprint, [key], Token));
        Assert.Empty(_store.Chats("one", true));
    }

    [Fact]
    public void AReplacementDuringDraftPublicationCannotReceiveTheOldScope()
    {
        Write("memories/MEMORY.md", "First review.");
        var preview = _importer.Preview(_source, "one", Token);
        var original = Assert.Single(preview.Assets);
        _importer.Apply(_source, "one", preview.Fingerprint, [original.Key], Token);
        Write("skills/new/SKILL.md", "New draft.");
        var next = _importer.Preview(_source, "one", Token);
        var selected = Assert.Single(next.Assets, x => !x.Existing);
        // Simulate an uncoordinated writer rotating the scope within the draft write transaction.
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Profile, "qwenpaw.db"), Pooling = false
        }.ToString());
        db.Open();
        using var rotate = db.CreateCommand();
        rotate.CommandText = """
            CREATE TRIGGER change_scope BEFORE UPDATE ON settings WHEN NEW.key LIKE 'agent-import:drafts:%'
            BEGIN UPDATE settings SET value = lower(hex(randomblob(16))) WHERE key = 'variable-scope:one'; END;
            """;
        rotate.ExecuteNonQuery();
        Assert.Throws<InvalidOperationException>(() => _importer.Apply(_source, "one", next.Fingerprint, [selected.Key], Token));
        Assert.Empty(_importer.Drafts("one"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
        GC.SuppressFinalize(this);
    }
}
