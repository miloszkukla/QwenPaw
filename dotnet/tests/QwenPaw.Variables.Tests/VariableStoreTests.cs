using System.Text.Json;

namespace QwenPaw.Variables.Tests;

public sealed class VariableStoreTests : VariableFixture
{
    [Fact]
    public async Task ReopenListsMetadataAndOnlyAnExplicitLookupReturnsTheValue()
    {
        var before = await Store.ListAsync(Ct);
        Assert.Equal(0, before.Revision);
        Assert.Empty(before.Variables);
        Assert.Null(await Store.ReadAsync(Name, Ct));
        var added = await Store.SetAsync(Name, Value, expectedRevision: before.Revision, cancellationToken: Ct);
        Assert.Equal(1, added.Revision);
        Assert.Equal(new VariableInfo(Name, false), Assert.Single(added.Variables));
        using var restart = new VariableStore(Folder, Agent, Key);
        Assert.Equal(added.Variables, (await restart.ListAsync(Ct)).Variables);
        Assert.Equal(Value, await restart.ReadAsync(Name, Ct));
        Assert.DoesNotContain(Value, added.ToString());
        Assert.DoesNotContain(Value, JsonSerializer.Serialize(added));
        Assert.DoesNotContain(Value, JsonSerializer.Serialize(restart));
        using var shell = await restart.ShellAsync(Ct);
        Assert.Empty(shell.Names);
        Assert.Equal(added.Revision, shell.Revision);
        Assert.Null(await restart.ReadAsync("UNCONFIGURED_TEST_KEY", Ct));
    }

    [Fact]
    public async Task AgentIdBindsTheFileAndTheCallerRetainsItsOwnKeyCopy()
    {
        byte[] key = Key;
        using var other = new VariableStore(Folder, "agent-two", key);
        Array.Clear(key);
        await Store.SetAsync(Name, Value, true, cancellationToken: Ct);
        Assert.Null(await other.ReadAsync(Name, Ct));
        await other.SetAsync(Name, "different value", cancellationToken: Ct);
        Assert.Equal(Value, await Store.ReadAsync(Name, Ct));
        using var second = new VariableStore(Folder, "agent-two", Key);
        Assert.Equal("different value", await second.ReadAsync(Name, Ct));
        using var selected = await second.ShellAsync(Ct);
        Assert.Empty(selected.Names);
        Assert.Equal(2, Directory.GetFiles(Folder, "*.qpv").Length);
    }

    [Fact]
    public async Task UpdatesAreRevisionCheckedAndSelectionIsRetainedByNameUntilRevoked()
    {
        var added = await Store.SetAsync(Name, Value, true, 0, Ct);
        byte[] initial = await File.ReadAllBytesAsync(StorePath, Ct);
        Assert.Equal(added.Revision, (await Store.SetAsync(Name, Value, cancellationToken: Ct)).Revision);
        Assert.Equal(initial, await File.ReadAllBytesAsync(StorePath, Ct));
        var changed = await Store.SetAsync(Name, "replacement", expectedRevision: added.Revision, cancellationToken: Ct);
        Assert.Equal(2, changed.Revision);
        Assert.True(Assert.Single(changed.Variables).AllowShell);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.DeleteAsync(Name, added.Revision, Ct));
        Assert.Equal("replacement", await Store.ReadAsync(Name, Ct));
        var cleared = await Store.SelectShellAsync([], changed.Revision, Ct);
        Assert.False(Assert.Single(cleared.Variables).AllowShell);
        var deleted = await Store.DeleteAsync(Name, cleared.Revision, Ct);
        Assert.Empty(deleted.Variables);
        Assert.True(deleted.Revision > cleared.Revision);
        Assert.Null(await Store.ReadAsync(Name, Ct));
        using var restarted = new VariableStore(Folder, Agent, Key);
        Assert.Equal(deleted.Revision, (await restarted.ListAsync(Ct)).Revision);
        Assert.Equal(deleted.Revision, (await restarted.DeleteAsync(Name, cancellationToken: Ct)).Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.SetAsync(Name, Value, true, 0, Ct));
        Assert.False(Assert.Single((await restarted.SetAsync(Name, Value, cancellationToken: Ct)).Variables).AllowShell);
    }

    [Fact]
    public async Task CaseInsensitiveIdentityPreservesExactOriginalSpellingInChild()
    {
        await Store.SetAsync("Sample_Key", Value, cancellationToken: Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SetAsync("SAMPLE_KEY", "new", cancellationToken: Ct));
        Assert.Equal(Value, await Store.ReadAsync("sample_key", Ct));
        await Store.SelectShellAsync(["SAMPLE_KEY"], cancellationToken: Ct);
        using var shell = await Store.ShellForAsync(["sample_key"], Ct);
        Assert.Equal(["Sample_Key"], shell.Names);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SelectShellAsync(["Sample_Key", "sample_key"], cancellationToken: Ct));
        Assert.Empty((await Store.DeleteAsync("sample_key", cancellationToken: Ct)).Variables);
    }

    [Fact]
    public async Task BatchMergeReplaceAndDeleteAreAtomicAndRevisionChecked()
    {
        var first = await Store.SetAsync(Name, Value, true, 0, Ct);
        var updated = await Store.UpdateAsync(new Dictionary<string, string>
        {
            ["Zulu"] = "unicode 🧪", ["Alpha"] = " text with spaces ", [Name] = "changed"
        }, first.Revision, Ct);
        Assert.Equal(2, updated.Revision);
        Assert.Equal(["Alpha", Name, "Zulu"], updated.Variables.Select(v => v.Name));
        Assert.True(updated.Variables.Single(v => v.Name == Name).AllowShell);
        Assert.Equal(" text with spaces ", await Store.ReadAsync("Alpha", Ct));
        Assert.Equal("unicode 🧪", await Store.ReadAsync("Zulu", Ct));
        var replacement = new Dictionary<string, string> { ["Alpha"] = "latest", ["Beta"] = Value };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.ReplaceAsync(replacement, first.Revision, Ct));
        var current = await Store.ReplaceAsync(replacement, updated.Revision, Ct);
        Assert.Equal(["Alpha", "Beta"], current.Variables.Select(v => v.Name));
        Assert.Null(await Store.ReadAsync(Name, Ct));
        Assert.All(current.Variables, v => Assert.False(v.AllowShell));
        Assert.Empty((await Store.DeleteManyAsync(["Alpha", "Beta"], current.Revision, Ct)).Variables);
    }

    [Fact]
    public async Task InvalidBatchDoesNotPartiallyPersistEarlierItemsOrDeletion()
    {
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        byte[] original = await File.ReadAllBytesAsync(StorePath, Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.UpdateAsync(new Dictionary<string, string>
            { ["First"] = "new", ["FIRST"] = "conflicting" }, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReplaceAsync(new Dictionary<string, string>
            { ["First"] = "first", ["Second"] = "invalid\n" }, 1, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.DeleteManyAsync([Name, "PATH"], 1, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SelectShellAsync([Name, "UNCONFIGURED"], 1, Ct));
        Assert.Equal(original, await File.ReadAllBytesAsync(StorePath, Ct));
        Assert.Equal(Value, await Store.ReadAsync(Name, Ct));
    }

    [Fact]
    public async Task ConcurrentStoresMergeUpdatesWithoutLostEntries()
    {
        var jobs = Enumerable.Range(0, 20).Select(async i =>
        {
            using var store = new VariableStore(Folder, Agent, Key);
            return await store.SetAsync($"EXAMPLE_{i}", $"sample-{i}", cancellationToken: Ct);
        });
        var revisions = (await Task.WhenAll(jobs)).Select(s => s.Revision).Order().ToArray();
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), revisions);
        var snapshot = await Store.ListAsync(Ct);
        Assert.Equal(20, snapshot.Revision);
        Assert.Equal(20, snapshot.Variables.Count);
        for (int i = 0; i < 20; i++)
            Assert.Equal($"sample-{i}", await Store.ReadAsync($"EXAMPLE_{i}", Ct));
    }

    [Fact]
    public async Task CancellationWhileWaitingForAnotherWriterLeavesOldDataUntouched()
    {
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using (var held = new FileStream(Assert.Single(Directory.GetFiles(Folder, "*.lock")),
                   FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Task pending = Store.SetAsync(Name, "stale", cancellationToken: cancel.Token);
            Assert.False(pending.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        Assert.Equal(Value, await Store.ReadAsync(Name, Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.DeleteAsync(Name, cancellationToken: cancel.Token));
    }

    [Fact]
    public async Task DisposedStoreCannotDecryptOrWrite()
    {
        await Store.SetAsync(Name, Value, cancellationToken: Ct);
        Store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Store.ListAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Store.ReadAsync(Name, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Store.SetAsync(Name, "new", cancellationToken: Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Store.ShellAsync(Ct));
    }
}
