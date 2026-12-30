using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The service crashed at each transition of an upload, a revision, a move, a folder's creation, a local and a web
/// deletion, a download and a conflict's preservation, then started again from the state the crash left on disk. Each
/// case must end converged, with one remote object per local one, nothing resurrected, no
/// bytes lost and no attempt left unsettled. A local deletion's crash is also followed by the loss of the root's engine
/// stores, and then only a copy Proton still holds live comes back.
/// </summary>
public sealed class CrashTests
{
    [Theory]
    [InlineData("remote:create-file:before:n.txt")]
    [InlineData("remote:create-file:lost:n.txt")]
    [InlineData("remote:create-file:after:n.txt")]
    [InlineData("engine-remote:create-file:after:n.txt")]
    public async Task UploadCrashedAtEachTransitionEndsAsOneRemoteFile(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("keep.txt", Content("keep", 1)));

        world.Write("r", "n.txt", Content("n", 1));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "n.txt"));
        Assert.Equal(Content("n", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "n.txt")!.Content);
    }

    [Theory]
    [InlineData("remote:write-revision:before:e.txt")]
    [InlineData("remote:write-revision:lost:e.txt")]
    [InlineData("remote:write-revision:after:e.txt")]
    [InlineData("engine-remote:write-revision:after:e.txt")]
    public async Task RevisionCrashedAtEachTransitionIsWrittenOnce(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("e.txt", Content("e", 1)));

        world.Write("r", "e.txt", Content("e", 2, 3000));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Single(world.RemoteEffects(root), effect => effect.Operation == "write-revision");
        Assert.Equal(Content("e", 2, 3000), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "e.txt")!.Content);
    }

    [Theory]
    [InlineData("remote:move:before:m2.txt")]
    [InlineData("remote:move:lost:m2.txt")]
    [InlineData("remote:move:after:m2.txt")]
    public async Task MoveCrashedAtEachTransitionKeepsOneRemoteObject(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("m.txt", Content("m", 1)));
        var identity = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "m.txt")!.Id;

        File.Move(Path.Combine(world.RootPath("r"), "m.txt"), Path.Combine(world.RootPath("r"), "m2.txt"));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(identity, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "m2.txt")!.Id);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    [Theory]
    [InlineData("remote:create-folder:before:f")]
    [InlineData("remote:create-folder:lost:f")]
    [InlineData("remote:create-folder:after:f")]
    [InlineData("engine-remote:create-folder:after:f")]
    public async Task FolderCreateCrashedAtEachTransitionEndsAsOneFolder(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("keep.txt", Content("keep", 1)));

        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "f"));
        await CrashAtAsync(world, point);
        world.Write("r", "f/inside.txt", Content("inside", 1));
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Single(world.RemoteTree(root).Root.Children, child => child.Name == "f");
    }

    /// <summary>A local deletion crashed at each transition stays deleted and is never downloaded back.</summary>
    [Theory]
    [InlineData("remote:trash:before:d.txt")]
    [InlineData("remote:trash:lost:d.txt")]
    [InlineData("remote:trash:after:d.txt")]
    public async Task LocalDeletionCrashedAtEachTransitionStaysDeleted(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("d.txt", Content("d", 1)), ("keep.txt", Content("keep", 1)));

        File.Delete(Path.Combine(world.RootPath("r"), "d.txt"));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "d.txt")));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "d.txt"));
    }

    /// <summary>
    /// A local deletion crashed at each transition of its trash request, after which the root's engine
    /// state is lost and adopted afresh. A trash Proton applied stays applied and the file stays gone. A trash never sent
    /// leaves Proton's copy live, and adoption brings it back with its bytes rather than taking it as lost. Neither path
    /// uploads anything again.
    /// </summary>
    [Theory]
    [InlineData("remote:trash:before:d.txt", true)]
    [InlineData("remote:trash:lost:d.txt", false)]
    [InlineData("remote:trash:after:d.txt", false)]
    public async Task LocalDeletionCrashedThenEngineStateLostIsNeitherUploadedAgainNorLost(string point, bool trashNeverSent)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("d.txt", Content("d", 1)), ("keep.txt", Content("keep", 1)));

        File.Delete(Path.Combine(world.RootPath("r"), "d.txt"));
        await CrashAtAsync(world, point);
        IntegrityTests.Damage(Path.Combine(world.CrashedState!, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "LocalAdapter.sqlite"));
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Contains("LocalAdapter.sqlite", Assert.Single(world.Driver!.Journal.Quarantines.OfRoot(root.Id)).Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
        Assert.Equal(Content("keep", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "keep.txt"), Cancel));
        if (trashNeverSent)
        {
            Assert.Equal(Content("d", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "d.txt"), Cancel));
        }
        else
        {
            Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "d.txt")));
            Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "d.txt"));
        }
    }

    [Theory]
    [InlineData("local:create-file:before:w.txt")]
    [InlineData("local:create-file:after:w.txt")]
    public async Task DownloadCrashedAtEachTransitionArrivesOnce(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("keep.txt", Content("keep", 1)));

        world.WebAdd(root, "w.txt", Content("w", 1));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(Content("w", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "w.txt"), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    [Theory]
    [InlineData("local:create-revision:before:v.txt")]
    [InlineData("local:create-revision:after:v.txt")]
    public async Task WebRevisionCrashedAtEachTransitionArrivesOnce(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)));

        world.WebEdit(root, "v.txt", Content("v", 2, 2500));
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(Content("v", 2, 2500), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "v.txt"), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    /// <summary>
    /// The engine holds a file with two names under the identity of each name, and a start finds by it that the engine still
    /// expects the file a web revision had replaced at one of them.
    /// </summary>
    [Fact]
    public async Task ARevisionOfALinkedFileCrashedBeforeItIsRecordedArrivesOnce()
    {
        await using var world = new DriverWorld();
        Directory.CreateDirectory(world.RootPath("r"));
        world.Write("r", "a.txt", Content("a", 1));
        DriveLinux.Testing.Os.HardLink(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        var root = await SyncedAsync(world);

        world.WebEdit(root, "a.txt", Content("web a", 2));
        await CrashAtAsync(world, "local:create-revision:after:a.txt");
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(world.RootPath("r")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(Content("web a", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "a.txt"), Cancel));
        Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "b.txt"), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    /// <summary>
    /// A crash before the engine recorded a web revision, with the file saved over before the next start, leaves nothing to
    /// roll back. What a process wrote to the replaced file meanwhile still comes back as a conflict copy.
    /// </summary>
    [Fact]
    public async Task ALateWriteOutlivesACrashAndASaveOverTheNewVersion()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)));
        var path = Path.Combine(world.RootPath("r"), "v.txt");
        var saved = Content("saved", 3);

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "v.txt", Content("v", 2, 2500));
            await CrashAtAsync(world, "local:create-revision:after:v.txt");
            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        File.WriteAllBytes(path + ".new", saved);
        File.Move(path + ".new", path, overwrite: true);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);
        await world.PassAsync();
        await SettleAsync(world);

        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        Assert.Single(Directory.GetFiles(world.RootPath("r")), file => File.ReadAllBytes(file).AsSpan().StartsWith("unique local edit"u8));
        Assert.Single(Directory.GetFiles(world.RootPath("r")), file => File.ReadAllBytes(file).AsSpan().SequenceEqual(saved));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A program that opens the new version after a crash and before the next start holds a file the start undoes. Its save
    /// is kept beside the version the engine then downloads again.
    /// </summary>
    [Fact]
    public async Task ASaveIntoANewVersionOpenedBeforeTheNextStartIsKept()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)));
        var path = Path.Combine(world.RootPath("r"), "v.txt");
        world.WebEdit(root, "v.txt", Content("v", 2, 2500));
        await CrashAtAsync(world, "local:create-revision:after:v.txt");

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            await world.RestartAfterCrashAsync();
            await SettleAsync(world);
            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        await world.PassAsync();
        await world.PassAsync();
        await SettleAsync(world);

        Assert.Equal(Content("v", 2, 2500), await File.ReadAllBytesAsync(path, Cancel));
        Assert.Single(Directory.GetFiles(world.RootPath("r")), file => File.ReadAllBytes(file).AsSpan().StartsWith("unique local edit"u8));
        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A rebuilt engine state stopped before its adoption came to a file a download had replaced knows neither the file at
    /// the path nor the one it replaced. The next start leaves the path as it is, where a rollback would bring the old
    /// version back beside the new one.
    /// </summary>
    [Fact]
    public async Task ARebuildStoppedBeforeItAdoptsAReplacedFileKeepsTheNewVersionAlone()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)));
        var path = Path.Combine(world.RootPath("r"), "v.txt");
        using (File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "v.txt", Content("v", 2, 2500));
            await world.PassAsync();
            Assert.Single(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
            await world.StopDriverAsync();
        }

        IntegrityTests.Damage(Path.Combine(world.StateDirectory, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "LocalAdapter.sqlite"));
        await world.StartFromStateAsync(world.StateDirectory);
        await CrashAtAsync(world, "local:create-file:before:v.txt");
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(["v.txt"], Directory.GetFiles(world.RootPath("r")).Select(Path.GetFileName));
        Assert.Equal(Content("v", 2, 2500), await File.ReadAllBytesAsync(path, Cancel));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
    }

    /// <summary>
    /// A rebuilt engine that has met a replaced file at the name of its conflict copy, and not yet the new version at the
    /// path, holds the replaced file without expecting it back there. A start then leaves both under the names they have.
    /// </summary>
    [Fact]
    public async Task ARebuildStoppedBesideAConflictCopyLeavesBothVersionsTheirNames()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)), ("keep.txt", Content("keep", 1)));
        world.Write("r", "v.txt", Content("local", 3, 1800));
        world.WebEdit(root, "v.txt", Content("v", 2, 2500));
        await CrashAtAsync(world, "local:create-revision:after:v.txt");
        IntegrityTests.Damage(Path.Combine(world.CrashedState!, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "LocalAdapter.sqlite"));
        await world.RestartAfterCrashAsync();
        await CrashAtAsync(world, "local:create-file:before:v.txt");
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);
        await world.PassAsync();
        await SettleAsync(world);

        var top = world.RootPath("r");
        Assert.Equal(Content("v", 2, 2500), await File.ReadAllBytesAsync(Path.Combine(top, "v.txt"), Cancel));
        Assert.Equal(Content("local", 3, 1800), await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(top, "*Edit conflict*")), Cancel));
        Assert.Equal(3, Directory.GetFiles(top).Length);
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Theory]
    [InlineData("local:delete:before:x.txt")]
    [InlineData("local:delete:after:x.txt")]
    public async Task WebDeletionCrashedAtEachTransitionStaysDeleted(string point)
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("x.txt", Content("x", 1)), ("keep.txt", Content("keep", 1)));

        world.WebDelete(root, "x.txt");
        await CrashAtAsync(world, point);
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "x.txt")));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    /// <summary>A conflict preserved before the crash stays open and visible, and the path stays deleted.</summary>
    [Fact]
    public async Task ConflictPreservedBeforeACrashStaysOpenAfterRestart()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("doc.txt", Content("doc", 1)), ("keep.txt", Content("keep", 1)));

        world.Write("r", "doc.txt", Content("doc", 2, 3000));
        world.WebDelete(root, "doc.txt");
        await CrashAtAsync(world, "guard:preserved:after:");
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "doc.txt")));
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
    }

    /// <summary>
    /// Downloads leave no receipt unsettled and no kept previous file once the root settles, so a later start has
    /// nothing to resolve and changes nothing.
    /// </summary>
    [Fact]
    public async Task SettledDownloadsLeaveNothingForTheNextStartToResolve()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("v.txt", Content("v", 1)));

        world.WebAdd(root, "w.txt", Content("w", 1));
        world.WebEdit(root, "v.txt", Content("v", 2, 2500));
        await SettleAsync(world);
        world.RemoteEffects(root);

        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        var before = world.LocalSnapshot("r");
        await world.RestartDriverAsync();
        await SettleAsync(world);

        Assert.Equal(before, world.LocalSnapshot("r"));
        Assert.Empty(world.RemoteEffects(root));
        AssertSettled(world, root);
    }

    /// <summary>A clean restart with nothing pending replays nothing.</summary>
    [Fact]
    public async Task RestartWithNothingPendingSendsNothing()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("b/c.txt", Content("c", 1)));

        await world.RestartDriverAsync();
        await SettleAsync(world);

        Assert.Empty(world.RemoteEffects(root));
        AssertSettled(world, root);
    }

    /// <summary>
    /// Web changes queued while the root was away are applied when it returns, without sending the
    /// root's unchanged files again.
    /// </summary>
    [Fact]
    public async Task RootReturningUnchangedReceivesQueuedWorkWithoutReseeding()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("b/c.txt", Content("c", 1)));
        var away = world.RootPath("r") + ".away";

        Directory.Move(world.RootPath("r"), away);
        world.WebAdd(root, "queued.txt", Content("queued", 1));
        Assert.Equal(RootState.SourceUnavailable, Assert.Single(await world.PassAsync()).State);
        Directory.Move(away, world.RootPath("r"));
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(Content("queued", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "queued.txt"), Cancel));
        Assert.Empty(world.RemoteEffects(root));
    }

    /// <summary>
    /// The root disappearing in the middle of a bulk removal stops every further remote removal, and
    /// the rest completes once the root is proved again.
    /// </summary>
    [Fact]
    public async Task RootLostDuringBulkRemovalStopsRemovalsUntilItReturns()
    {
        await using var world = new DriverWorld();
        var files = Enumerable.Range(0, 12).Select(index => ($"bulk/f{index}.txt", Content($"f{index}", 1, 64))).ToArray();
        var root = await SyncedAsync(world, [("keep.txt", Content("keep", 1)), .. files]);
        var away = world.RootPath("r") + ".away";
        var removed = 0;
        world.CrashWhen = point =>
        {
            if (point.StartsWith("remote:trash:after:", StringComparison.Ordinal) && ++removed == 1)
            {
                Directory.Move(world.RootPath("r"), away);
            }

            return false;
        };

        foreach (var (path, _) in files)
        {
            File.Delete(Path.Combine(world.RootPath("r"), path));
        }

        await world.PassAsync();
        var trashedWhileAway = world.RemoteEffects(root).Count(effect => effect.Operation == "trash");
        Assert.Equal(1, trashedWhileAway);
        Assert.Equal(RootState.SourceUnavailable, Assert.Single(await world.PassAsync()).State);

        world.CrashWhen = null;
        Directory.Move(away, world.RootPath("r"));
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(["keep.txt"], world.RemoteTree(root).Snapshot().Keys.Where(key => key != "bulk"));
    }

    /// <summary>Runs a pass that must crash at the named point, proving the crash happened rather than assuming it.</summary>
    private static async Task CrashAtAsync(DriverWorld world, string point)
    {
        world.CrashWhen = candidate => candidate == point;
        await world.PassAsync();
        Assert.True(world.CrashedState is not null, $"the pass never reached {point}; it reached {string.Join(", ", world.Points.Distinct())}");
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        var remote = world.RemoteTree(root).Snapshot();
        Assert.Equal(world.LocalSnapshot("r"), remote);
        Assert.DoesNotContain(remote.Keys, path => path.Contains("(# ", StringComparison.Ordinal));
        Assert.DoesNotContain(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State is AttemptState.Uncertain or AttemptState.Dispatched);
    }
}

/// <summary>Raised by a request the crash interrupted, or by any request from a driver that has crashed.</summary>
internal sealed class CrashedException() : IOException("The service crashed here");

/// <summary>
/// Passes every request through, reporting each transition to the world first, so a crash can fall between any two
/// steps the engine takes against storage. A file transfer's transitions are the start of its content, and its commit
/// before and after; a listing reports the moment before it is read, and a file opened for reading reports the moment
/// it is open.
/// </summary>
internal sealed class CrashingClient<TId>(IFileSystemClient<TId> origin, DriverWorld world, string side, int generation)
    : FileSystemClientDecoratorBase<TId>(origin)
    where TId : IEquatable<TId>
{
    public override async Task<IDestinationRevision<TId>> CreateFileAsync(
        NodeInfo<TId> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        Alive();
        var revision = await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        return new CrashingRevision<TId>(revision, this, "create-file", info.Path);
    }

    public override async Task<IDestinationRevision<TId>> CreateRevisionAsync(
        NodeInfo<TId> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        Alive();
        var revision = await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        return new CrashingRevision<TId>(revision, this, side.EndsWith("remote", StringComparison.Ordinal) ? "write-revision" : "create-revision", info.Path);
    }

    public override async Task MoveAsync(NodeInfo<TId> info, NodeInfo<TId> destinationInfo, CancellationToken cancellationToken)
    {
        // A rename names its destination; a move to another directory gives its path.
        var destination = string.IsNullOrEmpty(destinationInfo.Path) ? destinationInfo.Name : destinationInfo.Path;
        Point("move", "before", destination);
        await base.MoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);
        Point("move", "after", destination);
    }

    public override async Task DeleteAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        var operation = side.EndsWith("remote", StringComparison.Ordinal) ? "trash" : "delete";
        Point(operation, "before", info.Path);
        await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
        Point(operation, "after", info.Path);
    }

    public override Task<NodeInfo<TId>> GetInfoAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Alive();
        return base.GetInfoAsync(info, cancellationToken);
    }

    public override IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Alive();
        Point("enumerate", "before", info.Path);
        return base.EnumerateAsync(info, cancellationToken);
    }

    public override async Task<NodeInfo<TId>> CreateDirectoryAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Point("create-folder", "before", info.Path);
        var created = await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
        Point("create-folder", "after", info.Path);
        return created;
    }

    public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Alive();
        var revision = await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
        try
        {
            Point("read", "opened", info.Path);
        }
        catch
        {
            await revision.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return revision;
    }

    internal void Point(string operation, string phase, string? path) => world.Point($"{side}:{operation}:{phase}:{path}", generation);

    /// <summary>Fails a request from a driver that has crashed.</summary>
    private void Alive() => world.Point(string.Empty, generation);
}

/// <summary>A file being written, whose commit reports its transitions.</summary>
internal sealed class CrashingRevision<TId>(IDestinationRevision<TId> origin, CrashingClient<TId> client, string operation, string? path)
    : DelegatingDestinationRevision<TId>(origin)
    where TId : IEquatable<TId>
{
    /// <summary>Reports the moment content writing begins, after the source's digest was taken and before any content is read.</summary>
    public override Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        client.Point(operation, "writing", path);
        return Inner.WriteContentAsync(source, expectedChecksum, cancellationToken);
    }

    public override async Task<NodeInfo<TId>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        client.Point(operation, "before", path);
        var result = await Inner.FinishAsync(expectedChecksum, cancellationToken).ConfigureAwait(false);
        client.Point(operation, "after", path);
        return result;
    }
}

/// <summary>Lets a registry be released with the crashed driver that used it.</summary>
internal sealed class DisposingRegistry(RootRegistry registry) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        registry.Dispose();
        return ValueTask.CompletedTask;
    }
}
