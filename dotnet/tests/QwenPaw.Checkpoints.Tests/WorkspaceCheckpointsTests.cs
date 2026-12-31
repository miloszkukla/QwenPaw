using System.IO.Compression;
using System.Runtime.InteropServices;

namespace QwenPaw.Checkpoints.Tests;

public sealed class WorkspaceCheckpointsTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("paw-test-");
    private readonly string workspace;
    private readonly string storage;
    private readonly WorkspaceCheckpoints service;

    public WorkspaceCheckpointsTests()
    {
        workspace = root.CreateSubdirectory("project").FullName;
        storage = Path.Combine(root.FullName, "storage");
        service = new WorkspaceCheckpoints(workspace, storage, "one");
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Archive(CheckpointInfo info) =>
        Directory.EnumerateFiles(storage, info.Id + ".zip", SearchOption.AllDirectories).Single();

    [Fact]
    public async Task DiffSurvivesRestartAndRestoreOnlyAppliesSelectedChanges()
    {
        var selected = Write("src/main.cs", "before");
        var skipped = Write("notes.md", "leave me");
        var removed = Write("empty.dat", "");
        var first = await service.SnapshotAsync("一次 / first");
        Write("src/main.cs", "after");
        Write("notes.md", "new");
        File.Delete(removed);
        var added = Write("added", "after");
        var second = await service.SnapshotAsync("second");

        var reopened = new WorkspaceCheckpoints(workspace, storage, "one");
        Assert.Equal([second, first], await reopened.ListAsync());
        var preview = await reopened.DiffAsync(first.Id);
        Assert.Equal(preview, await reopened.DiffAsync(first.Id, second.Id));
        Assert.Equal(["added", "empty.dat", "notes.md", "src/main.cs"], preview.Select(c => c.Path));
        Assert.Equal([FileChangeKind.Added, FileChangeKind.Deleted, FileChangeKind.Modified, FileChangeKind.Modified],
            preview.Select(c => c.Kind));
        Assert.Equal("after", File.ReadAllText(selected));
        Assert.True(File.Exists(added));

        var backup = await reopened.RestoreAsync(first.Id,
            [preview[0], preview[1], preview[3] with { Path = @"src\main.cs" }]);
        Assert.True(backup.IsPreRestore);
        Assert.Empty(await reopened.DiffAsync(backup.Id, second.Id));
        Assert.Equal("before", File.ReadAllText(selected));
        Assert.Equal("new", File.ReadAllText(skipped));
        Assert.Empty(File.ReadAllBytes(removed));
        Assert.False(File.Exists(added));
        Assert.Equal("notes.md", Assert.Single(await reopened.DiffAsync(first.Id)).Path);

        await reopened.RestoreAsync(backup.Id, await reopened.DiffAsync(backup.Id));
        Assert.Empty(await reopened.DiffAsync(second.Id));
    }

    [Fact]
    public async Task BinaryContentAndExecutablePermissionsRoundTrip()
    {
        var path = Write("entry", "");
        var original = new byte[200_000];
        new Random(9).NextBytes(original);
        File.WriteAllBytes(path, original);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode);

        var snapshot = await service.SnapshotAsync("binary");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var change = Assert.Single(await service.DiffAsync(snapshot.Id));
            Assert.Equal(change.Before!.Sha256, change.After!.Sha256);
            Assert.NotEqual(change.Before.Mode, change.After.Mode);
        }
        File.WriteAllBytes(path, [0, 0xFF]);
        await service.RestoreAsync(snapshot.Id, await service.DiffAsync(snapshot.Id));
        Assert.Equal(original, File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(mode, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task RuntimeAndGeneratedFilesStayOutsideSnapshots()
    {
        foreach (var file in new[] { "jobs.json", "memory/notes.md", "MEMORY.md", "sessions/chat.db",
                     ".git/config", ".qwenpaw/state", "chats.json", "nested/.env.local", "src/bin/log",
                     "node_modules/module/index.js", "obj/cache", "project.lock", "credentials.yaml",
                     "providers.json", "sub/private-key.csv", "sub/.aws/config", "session.db-wal" })
            Write(file, "private");
        Write("src/jobs.json", "source");
        var checkpoint = await service.SnapshotAsync("scope");
        Assert.Equal(1, checkpoint.FileCount);
        using var archive = ZipFile.OpenRead(Archive(checkpoint));
        Assert.Equal(["files/src/jobs.json", "manifest.json"], archive.Entries.Select(entry => entry.FullName));
    }

    [Fact]
    public async Task NoImplicitOrStaleRestoreOrBackup()
    {
        var file = Write("main", "one");
        var snapshot = await service.SnapshotAsync("first");
        Write("main", "two");
        var preview = Assert.Single(await service.DiffAsync(snapshot.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => service.RestoreAsync(snapshot.Id, []));
        await Assert.ThrowsAsync<ArgumentException>(() => service.RestoreAsync(snapshot.Id, [preview, preview]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreAsync(snapshot.Id, [preview with { Path = "missing" }]));
        Write("main", "three");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(snapshot.Id, [preview]));
        Assert.Single(await service.ListAsync());
        Assert.Empty(Directory.GetFiles(storage, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal("three", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("../out")]
    [InlineData(@"sub\..\out")]
    [InlineData("C:/absolute")]
    [InlineData("doc:stream")]
    [InlineData("/absolute")]
    [InlineData("folder//item")]
    [InlineData("sessions/private")]
    [InlineData(".git/config")]
    [InlineData("sub/.env")]
    [InlineData("MEMORY.md")]
    public async Task RejectsUnsafeSelections(string path)
    {
        var snapshot = await service.SnapshotAsync("empty");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RestoreAsync(snapshot.Id, [new FileChange(path, null, null)]));
        Assert.Single(await service.ListAsync());
    }

    [Fact]
    public async Task SessionsAndWorkspacesAreIsolatedEvenIfAnArchiveIsCopied()
    {
        var otherWorkspace = root.CreateSubdirectory("other").FullName;
        var snapshot = await service.SnapshotAsync("only here");
        foreach (var other in new[]
                 {
                     new WorkspaceCheckpoints(workspace, storage, "two"),
                     new WorkspaceCheckpoints(otherWorkspace, storage, "one")
                 })
        {
            Assert.Empty(await other.ListAsync());
            await Assert.ThrowsAsync<FileNotFoundException>(() => other.DiffAsync(snapshot.Id));
            var otherSnapshot = await other.SnapshotAsync("different");
            var copied = Path.Combine(Path.GetDirectoryName(Archive(otherSnapshot))!, snapshot.Id + ".zip");
            File.Copy(Archive(snapshot), copied);
            await Assert.ThrowsAsync<InvalidDataException>(() => other.DiffAsync(snapshot.Id));
            File.Delete(copied);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => service.DiffAsync("../escape"));
        Assert.Throws<ArgumentException>(() => new WorkspaceCheckpoints(workspace, Path.Combine(workspace, ".cache"), "one"));
    }

    [Fact]
    public async Task RollbackRecoversEarlierWritesAfterPayloadCorruption()
    {
        var first = Write("a", "initial");
        var last = Write("z", "initial");
        var checkpoint = await service.SnapshotAsync("test");
        Write("a", "changed");
        Write("z", "changed");
        var preview = await service.DiffAsync(checkpoint.Id);
        using (var zip = ZipFile.Open(Archive(checkpoint), ZipArchiveMode.Update))
        {
            zip.GetEntry("files/z")!.Delete();
            using var entry = zip.CreateEntry("files/z").Open();
            entry.Write("corrupt"u8);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => service.RestoreAsync(checkpoint.Id, preview));
        Assert.Equal("changed", File.ReadAllText(first));
        Assert.Equal("changed", File.ReadAllText(last));
        Assert.Contains(await service.ListAsync(), item => item.IsPreRestore);
        Assert.Empty(Directory.GetFiles(workspace, ".qwenpaw-restore-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SymlinkAncestorsLeavesAndStoreCannotRedirectWrites()
    {
        if (OperatingSystem.IsWindows())
            return;

        var file = Write("sub/file", "before");
        var checkpoint = await service.SnapshotAsync("target");
        var outside = root.CreateSubdirectory("outside").FullName;
        var protectedFile = Path.Combine(outside, "file");
        File.WriteAllText(protectedFile, "outside");
        File.Delete(file);
        var preview = await service.DiffAsync(checkpoint.Id);
        File.CreateSymbolicLink(file, protectedFile);
        Assert.Equal(0, (await service.SnapshotAsync("skip link")).FileCount);
        await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(checkpoint.Id, preview));
        File.Delete(file);
        var parent = Path.GetDirectoryName(file)!;
        Directory.Delete(parent);
        Directory.CreateSymbolicLink(parent, outside);
        await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(checkpoint.Id, preview));
        Assert.Equal("outside", File.ReadAllText(protectedFile));

        var redirected = Path.Combine(root.FullName, "redirect");
        Directory.CreateSymbolicLink(redirected, outside);
        var unsafeStore = new WorkspaceCheckpoints(workspace, redirected, "one");
        await Assert.ThrowsAsync<IOException>(() => unsafeStore.SnapshotAsync("blocked"));
        Assert.Single(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task SkipsLinuxPipesAndHardLinks()
    {
        if (!OperatingSystem.IsLinux())
            return;

        [DllImport("libc", EntryPoint = "mkfifo")]
        static extern int MakePipe(string path, uint mode);

        [DllImport("libc", EntryPoint = "link")]
        static extern int Link(string source, string destination);

        var external = Path.Combine(root.FullName, "private");
        File.WriteAllText(external, "outside");
        Assert.Equal(0, MakePipe(Path.Combine(workspace, "events"), 0x180));
        Assert.Equal(0, Link(external, Path.Combine(workspace, "hardlink")));
        Assert.Equal(0, (await service.SnapshotAsync("skip")).FileCount);
    }

    [Fact]
    public async Task QuiescesAcrossInstancesAndReleasesLeaseOnCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        var guard = new Guard(async () =>
        {
            await Assert.ThrowsAsync<IOException>(() => service.SnapshotAsync("busy"));
            cancelled.Cancel();
        });
        var guarded = new WorkspaceCheckpoints(workspace, storage, "two", guard);
        Write("file", "content");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => guarded.SnapshotAsync("cancel", cancelled.Token));
        Assert.True(guard.Released);
        Assert.Empty(await guarded.ListAsync());
        await service.SnapshotAsync("available");
    }

    private sealed class Guard(Func<Task> onAcquire) : IWorkspaceGuard, IAsyncDisposable
    {
        public bool Released { get; private set; }

        public async ValueTask<IAsyncDisposable> QuiesceAsync(string workspace, CancellationToken cancellationToken)
        {
            await onAcquire();
            return this;
        }

        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose() => root.Delete(recursive: true);
}
