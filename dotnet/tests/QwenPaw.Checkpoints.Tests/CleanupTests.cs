using System.IO.Compression;

namespace QwenPaw.Checkpoints.Tests;

public sealed class CleanupTests : CheckpointFixture
{
    [Fact]
    public async Task PreviewDoesNotMutateAndNormalCleanupHonorsBothAgeAndCount()
    {
        var settings = await Service.SetOptionsAsync(new(true, KeepCount: 1, KeepDays: 7, DebounceSeconds: 0));
        var earliest = await Capture("one");
        var middle = await Capture("two");
        var latest = await Capture("three");
        var manual = await Service.SnapshotAsync("named");
        Assert.Empty((await Service.PreviewCleanupAsync()).Remove);
        await Service.SetOptionsAsync(settings with { KeepDays = 0 });
        var plan = await Service.PreviewCleanupAsync();
        Assert.False(plan.Compact);
        Assert.False(plan.IsReset);
        Assert.Equal([middle.Id, earliest.Id], plan.Remove.Select(x => x.Id));
        Assert.Equal(2, plan.Kept);
        Assert.Equal(new FileInfo(Archive(earliest.Id)).Length + new FileInfo(Archive(middle.Id)).Length, plan.Bytes);
        Assert.Equal(4, (await Service.ListAsync()).Count);
        Assert.Equal(2, await Reopen().ApplyCleanupAsync(plan.Token));
        Assert.Equal([manual.Id, latest.Id], (await Service.ListAsync()).Select(x => x.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyCleanupAsync(plan.Token));
        Assert.Equal("three", File.ReadAllText(Path.Combine(Workspace, "note.md")));
    }

    [Fact]
    public async Task CompactPreservesManualCheckpointsActiveHeadAndRecentRecovery()
    {
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0));
        var manual = await Service.SnapshotAsync("keep");
        var first = await Capture("one");
        var second = await Capture("two");
        var recovery = await Service.RestoreSelectedAsync(await Service.PreviewRestoreAsync(first.Id), ["note.md"]);
        var plan = await Service.PreviewCleanupAsync(compact: true);
        Assert.Equal(second.Id, Assert.Single(plan.Remove).Id);
        Assert.True(plan.Compact);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyCleanupAsync(plan.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ResetAsync(plan.Token));
        Assert.Equal(1, await Service.ApplyCleanupAsync(plan.Token, compact: true));
        Assert.Equal([recovery.Id, first.Id, manual.Id], (await Service.TimelineAsync()).Select(x => x.Id));
        Assert.Equal(first, await Service.ResolveTargetAsync("HEAD"));
    }

    [Fact]
    public async Task ChangingSettingsOrTimelineInvalidatesPreviewTokenAcrossInstances()
    {
        await Service.SetOptionsAsync(new(true, DebounceSeconds: 0));
        await Capture("one");
        await Capture("two");
        var plan = await Service.PreviewCleanupAsync(compact: true);
        await Reopen().SetOptionsAsync(new(true, KeepCount: 1, DebounceSeconds: 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyCleanupAsync(plan.Token, true));
        plan = await Service.PreviewCleanupAsync(compact: true);
        await Reopen().SnapshotAsync("third");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyCleanupAsync(plan.Token, true));
        Assert.Equal(3, (await Service.ListAsync()).Count);
        await Assert.ThrowsAsync<ArgumentException>(() => Service.ResetAsync("../remove"));
    }

    [Fact]
    public async Task ResetOnlyRemovesCurrentSessionArchivesAndDisablesAutomation()
    {
        await Service.SetOptionsAsync(new(true, DebounceSeconds: 0));
        var point = await Capture("workspace source");
        await Service.SnapshotAsync("manual");
        var sibling = Reopen("other");
        var other = await sibling.SnapshotAsync("unrelated");
        var session = SessionFolder(point.Id);
        var userZip = Path.Combine(session, "family.zip");
        var unknown = Path.Combine(session, "personal.md");
        var subfolder = Path.Combine(session, "folder");
        Directory.CreateDirectory(subfolder);
        File.WriteAllBytes(userZip, [7, 8, 9]);
        File.WriteAllText(unknown, "keep me");
        File.WriteAllText(Path.Combine(subfolder, "memo.md"), "nested");
        var plan = await Service.PreviewResetAsync();
        Assert.True(plan.IsReset);
        Assert.Equal(2, plan.Remove.Count);
        Assert.Equal(0, plan.Kept);
        Assert.Equal(2, (await Service.ListAsync()).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sibling.ResetAsync(plan.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyCleanupAsync(plan.Token));
        Assert.Equal(2, await Service.ResetAsync(plan.Token));
        Assert.Empty(await Reopen().ListAsync());
        Assert.False((await Reopen().GetOptionsAsync()).Automatic);
        Assert.Equal(other, Assert.Single(await sibling.ListAsync()));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(userZip));
        Assert.Equal("keep me", File.ReadAllText(unknown));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(subfolder, "memo.md")));
        Assert.Equal("workspace source", File.ReadAllText(Path.Combine(Workspace, "note.md")));
        Assert.Empty(Directory.GetFiles(Storage, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DamagedPayloadDuringResetRollsBackEveryStagedArchive()
    {
        Write("initial");
        var first = await Service.SnapshotAsync("oldest");
        Write("updated");
        var next = await Service.SnapshotAsync("newest");
        using (var zip = ZipFile.Open(Archive(first.Id), ZipArchiveMode.Update))
        {
            zip.GetEntry("files/note.md")!.Delete();
            using var stream = zip.CreateEntry("files/note.md").Open();
            stream.Write("corrupt"u8);
        }
        var plan = await Service.PreviewResetAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Service.ResetAsync(plan.Token));
        Assert.Equal([next.Id, first.Id], (await Service.ListAsync()).Select(s => s.Id));
        Assert.Empty(Directory.GetFiles(Storage, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal("updated", File.ReadAllText(Path.Combine(Workspace, "note.md")));
    }

    [Fact]
    public async Task ForeignZipMatchingFilenamePatternFailsClosed()
    {
        var point = await Service.SnapshotAsync("owner");
        var folder = SessionFolder(point.Id);
        var path = Path.Combine(folder, new string('a', 64) + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            zip.CreateEntry("family-photo.png");
        await Assert.ThrowsAsync<InvalidDataException>(() => Service.PreviewResetAsync());
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(Archive(point.Id)));
    }

    [Fact]
    public async Task SettingsAndArchiveLinkSubstitutionCannotRedirectDeletion()
    {
        if (OperatingSystem.IsWindows()) return;
        var point = await Service.SnapshotAsync("owner");
        var archive = Archive(point.Id);
        var settings = Path.Combine(SessionFolder(point.Id), ".native-checkpoints-v1.json");
        var outside = Path.Combine(Root.FullName, "important.md");
        File.WriteAllText(outside, "unrelated");
        var preview = await Service.PreviewResetAsync();
        File.CreateSymbolicLink(settings, outside);
        await Assert.ThrowsAnyAsync<IOException>(() => Service.ResetAsync(preview.Token));
        await Assert.ThrowsAnyAsync<IOException>(() => Service.SetOptionsAsync(new(Automatic: true)));
        File.Delete(settings);
        File.Move(archive, archive + ".kept");
        File.CreateSymbolicLink(archive, outside);
        await Assert.ThrowsAnyAsync<IOException>(() => Service.ResetAsync(preview.Token));
        Assert.Equal("unrelated", File.ReadAllText(outside));
        Assert.True(File.Exists(archive + ".kept"));
    }

    [Fact]
    public async Task MovedSessionFolderCannotRedirectMaintenanceIntoAnotherDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var point = await Service.SnapshotAsync("owner");
        var folder = SessionFolder(point.Id);
        var plan = await Service.PreviewResetAsync();
        string moved = folder + "-moved";
        Directory.Move(folder, moved);
        Directory.CreateSymbolicLink(folder, moved);
        await Assert.ThrowsAnyAsync<IOException>(() => Service.ResetAsync(plan.Token));
        Assert.True(File.Exists(Path.Combine(moved, point.Id + ".zip")));
    }

    [Fact]
    public async Task InvalidOrUnexpectedPrivateMetadataIsPreserved()
    {
        var point = await Service.SnapshotAsync("owner");
        string path = Path.Combine(SessionFolder(point.Id), ".native-checkpoints-v1.json");
        var preview = await Service.PreviewResetAsync();
        File.WriteAllText(path, """{"other":"keep"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => Service.ResetAsync(preview.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => Service.SetOptionsAsync(new(Automatic: true)));
        Assert.Equal("""{"other":"keep"}""", File.ReadAllText(path));
        Assert.True(File.Exists(Archive(point.Id)));
    }

    [Fact]
    public async Task UnmarkedImportedArchivesRemainManual()
    {
        await Service.SetOptionsAsync(new(true, DebounceSeconds: 0));
        var original = await Capture("test");
        File.Delete(Path.Combine(SessionFolder(original.Id), ".native-checkpoints-v1.json"));
        var imported = Reopen();
        Assert.Equal(CheckpointKind.Manual, Assert.Single(await imported.TimelineAsync()).Kind);
        Assert.False((await imported.GetOptionsAsync()).Automatic);
        await imported.SnapshotAsync("current");
        Assert.Empty((await imported.PreviewCleanupAsync(compact: true)).Remove);
    }
}
