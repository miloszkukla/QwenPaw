using System.Runtime.InteropServices;

namespace QwenPaw.Checkpoints.Tests;

public sealed class CheckpointBoundaryTests : CheckpointFixture
{
    [Fact]
    public async Task ReplacingSessionWithASymlinkDuringQuiescenceStopsPublication()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("initial");
        var checkpoint = await Service.SnapshotAsync("first");
        string folder = SessionFolder(checkpoint.Id);
        string previous = folder + "-old";
        string outside = Root.CreateSubdirectory("outside").FullName;
        var guard = new Guard(() =>
        {
            Directory.Move(folder, previous);
            Directory.CreateSymbolicLink(folder, outside);
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<IOException>(() => Reopen(guard: guard).SnapshotAsync("blocked"));
        Assert.True(guard.Released);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Single(Directory.GetFiles(previous));
    }

    [Fact]
    public async Task SymlinkLockCannotCreateAnExternalFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var checkpoint = await Service.SnapshotAsync("first");
        string owner = Directory.GetParent(SessionFolder(checkpoint.Id))!.FullName;
        string gate = Path.Combine(owner, "active.lock");
        File.Delete(gate);
        string outside = Path.Combine(Root.FullName, "outside.md");
        File.CreateSymbolicLink(gate, outside);
        await Assert.ThrowsAnyAsync<IOException>(() => Service.PreviewResetAsync());
        Assert.False(File.Exists(outside));
        Assert.True(File.Exists(Archive(checkpoint.Id)));
    }

    [Fact]
    public async Task HardLinkedArchiveIsNotARemovalCandidateOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        [DllImport("libc", EntryPoint = "link")]
        static extern int Link(string source, string destination);

        var snapshot = await Service.SnapshotAsync("first");
        var plan = await Service.PreviewResetAsync();
        string outside = Path.Combine(Root.FullName, "external.zip");
        string archive = Archive(snapshot.Id);
        Assert.Equal(0, Link(archive, outside));
        await Assert.ThrowsAnyAsync<IOException>(() => Service.ResetAsync(plan.Token));
        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(archive));
    }

    [Fact]
    public async Task CancelledMaintenanceDoesNotDeleteAnything()
    {
        await Service.SetOptionsAsync(new(true, DebounceSeconds: 0));
        await Capture("one");
        await Capture("two");
        var reset = await Service.PreviewResetAsync();
        var cleanup = await Service.PreviewCleanupAsync(compact: true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.ResetAsync(reset.Token, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.ApplyCleanupAsync(cleanup.Token, true, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.PreviewCleanupAsync(false, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.TimelineAsync(cancellationToken: cts.Token));
        Assert.True((await Service.GetOptionsAsync()).Automatic);
        Assert.Equal(2, (await Service.ListAsync()).Count);
    }

    [Fact]
    public async Task ForgedRestoreCannotChangeCurrentContentOrAuthorizeOtherPaths()
    {
        string path = Write("initial");
        var first = await Service.SnapshotAsync("first");
        Write("next");
        var preview = await Service.PreviewRestoreAsync(first.Id);
        var change = Assert.Single(preview.Changes);
        var forged = preview with { Changes = [change with { Before = null }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service.RestoreSelectedAsync(forged, ["note.md"], allowDeletes: true));
        Assert.Equal("next", File.ReadAllText(path));
        Assert.Single(await Service.ListAsync());
    }
}
