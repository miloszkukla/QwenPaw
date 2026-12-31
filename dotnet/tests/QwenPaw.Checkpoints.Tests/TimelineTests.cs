using System.IO.Compression;
using System.Text.Json;

namespace QwenPaw.Checkpoints.Tests;

public sealed class TimelineTests : CheckpointFixture
{
    [Fact]
    public async Task LegacyZipShapeIsPreservedAndTargetsAreSessionLocal()
    {
        Write("first");
        var first = await Service.SnapshotAsync("release / 第一");
        Write("second");
        var second = await Service.SnapshotAsync("two");
        using (var zip = ZipFile.OpenRead(Archive(first.Id)))
        {
            Assert.Equal(["files/note.md", "manifest.json"], zip.Entries.Select(e => e.FullName));
            using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            Assert.Equal(["Scope", "Name", "CreatedUtc", "IsPreRestore", "Files"],
                manifest.RootElement.EnumerateObject().Select(p => p.Name));
        }
        var reopened = Reopen();
        var rows = await reopened.TimelineAsync();
        Assert.Equal([second.Id, first.Id], rows.Select(r => r.Id));
        Assert.Equal([1, 2], rows.Select(r => r.Index));
        Assert.All(rows, entry => Assert.Equal(CheckpointKind.Manual, entry.Kind));
        Assert.Equal(first.Id, rows[0].ParentId);
        Assert.True(rows[0].IsHead);
        Assert.False(rows[1].IsHead);
        Assert.Equal(new FileInfo(Archive(first.Id)).Length, rows[1].Bytes);
        Assert.Single(await reopened.TimelineAsync(1));
        Assert.Equal(first, await reopened.ResolveTargetAsync("#2"));
        Assert.Equal(first, await reopened.ResolveTargetAsync("2"));
        Assert.Equal(first, await reopened.ResolveTargetAsync(first.Name));
        Assert.Equal(first, await reopened.ResolveTargetAsync(first.Id[..12].ToUpperInvariant()));
        Assert.Equal(first, await reopened.ResolveTargetAsync(first.Id));
        Assert.Equal(second, await reopened.ResolveTargetAsync("HEAD"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Reopen("other").ResolveTargetAsync(first.Id));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Reopen("other").ResolveTargetAsync(first.Name));
    }

    [Fact]
    public async Task RejectAmbiguousNamesAndUnsafeOrMissingSelectors()
    {
        Write("first");
        var a = await Service.SnapshotAsync("milestone");
        Write("second");
        var b = await Service.SnapshotAsync("milestone");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ResolveTargetAsync("milestone"));
        Assert.Equal(a, await Service.ResolveTargetAsync(a.Id));
        Assert.Equal(b, await Service.ResolveTargetAsync("#1"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service.ResolveTargetAsync("#0"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service.ResolveTargetAsync("#3"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Service.ResolveTargetAsync("../../other"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Service.ResolveTargetAsync("not-a-real-id"));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Service.ResolveTargetAsync(" "));
    }

    [Fact]
    public async Task RestorePreviewPinsTargetEvenWhenIndexChangesAndRecordsBranchHead()
    {
        var path = Write("initial");
        var original = await Service.SnapshotAsync("original");
        Write("edited");
        Write("added", "after.md");
        var preview = await Service.PreviewRestoreAsync("#1");
        Assert.Equal(original, preview.Target);
        var next = await Reopen().SnapshotAsync("later");
        Assert.Equal(next, await Service.ResolveTargetAsync("#1"));
        var recovery = await Service.RestoreSelectedAsync(preview, ["note.md"]);
        Assert.True(recovery.IsPreRestore);
        Assert.Equal("initial", File.ReadAllText(path));
        Assert.True(File.Exists(Path.Combine(Workspace, "after.md")));
        var restored = await Reopen().TimelineAsync();
        Assert.Equal(original.Id, Assert.Single(restored, point => point.IsHead).Id);
        Assert.Equal(CheckpointKind.PreRestore, restored[0].Kind);
        Assert.Equal(next.Id, restored[0].ParentId);
        var branch = await Reopen().SnapshotAsync("after restore");
        var timeline = await Service.TimelineAsync();
        Assert.Equal(branch.Id, timeline[0].Id);
        Assert.Equal(original.Id, timeline[0].ParentId);
        Assert.True(timeline[0].IsHead);
        Assert.Equal(branch, await Service.ResolveTargetAsync("HEAD"));
    }

    [Fact]
    public async Task AddedFilesRequireSeparateExplicitDeletionApproval()
    {
        Write("initial");
        var before = await Service.SnapshotAsync("before");
        var added = Write("valuable", "added.md");
        var preview = await Service.PreviewRestoreAsync(before.Id[..10]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.RestoreSelectedAsync(preview, ["added.md"]));
        Assert.True(File.Exists(added));
        Assert.Single(await Service.ListAsync());
        var recovery = await Service.RestoreSelectedAsync(preview, ["added.md"], allowDeletes: true);
        Assert.False(File.Exists(added));
        var undo = await Service.PreviewRestoreAsync(recovery.Id);
        await Service.RestoreSelectedAsync(undo, ["added.md"]);
        Assert.Equal("valuable", File.ReadAllText(added));
    }

    [Fact]
    public async Task RejectStaleSelectionsWithoutPublishingRecovery()
    {
        var path = Write("a", "docs/note.md");
        await Service.SnapshotAsync("base");
        Write("b", "docs/note.md");
        var preview = await Service.PreviewRestoreAsync("base");
        await Assert.ThrowsAsync<ArgumentException>(() => Service.RestoreSelectedAsync(preview, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Service.RestoreSelectedAsync(preview, ["unlisted"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Service.RestoreSelectedAsync(preview, ["docs/note.md", @"docs\note.md"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service.RestoreSelectedAsync(preview, ["../docs/note.md"]));
        Write("third party change", "docs/note.md");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.RestoreSelectedAsync(preview, ["docs/note.md"]));
        Assert.Equal("third party change", File.ReadAllText(path));
        Assert.Single(await Service.ListAsync());
    }
}
