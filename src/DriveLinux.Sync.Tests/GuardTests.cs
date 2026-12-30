using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Web deletions stay deleted and uncertain creates are proved, against the synthetic remote.
/// </summary>
public sealed class GuardTests
{
    private static readonly string[] FolderOnly = ["f"];

    /// <summary>A folder deleted on the web is moved whole into the recovery area, so whatever reached its files after the guard read them is still there.</summary>
    [Fact]
    public async Task AFolderDeletedOnTheWebIsKeptWholeInTheRecoveryArea()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/doc.txt", Content("doc", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.WebDelete(root, "a");
        await world.PassAsync();
        await world.PassAsync();

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "a", "doc.txt")));
        var entry = Assert.Single(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
        Assert.Equal("a", entry.Manifest.OriginalPath);
        Assert.Equal(Content("doc", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), entry.ObjectPath, "doc.txt"), Cancel));
    }

    /// <summary>A node that reads live was moved rather than deleted, so nothing about it is paired and the folder at its old path is not walked.</summary>
    [Fact]
    public async Task ANodeThatReadsLiveIsNeverPaired()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "doc.txt", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var pairings = 0;
        world.Driver!.DeletionGuardPairing += _ => pairings++;

        world.ReportMovedOutOfView(root, "doc.txt");
        await world.PassAsync();

        Assert.Equal(0, pairings);
    }

    /// <summary>The deletions of a batch are paired together, so each is read from Proton once rather than again for every deletion after it.</summary>
    [Fact]
    public async Task EveryDeletionInABatchIsPairedInOneRoundBetweenPasses()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var names = Enumerable.Range(0, 8).Select(index => $"doc{index}.txt").ToList();
        foreach (var name in names)
        {
            world.Write("r", name, Content(name, 1));
        }

        await world.StartDriverAsync();
        await world.PassAsync();
        var pairings = 0;
        world.Driver!.DeletionGuardPairing += _ => pairings++;

        world.WebDeleteTogether(root, names);

        await world.PassAsync();

        Assert.Equal(1, pairings);
        Assert.All(names, name => Assert.False(File.Exists(Path.Combine(world.RootPath("r"), name))));
    }

    [Fact]
    public async Task EditRacingAWebDeletionKeepsThePathDeletedAndTheEditInRecovery()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "doc.txt", Content("doc", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Write("r", "doc.txt", Content("doc", 2, 3000));
        world.WebDelete(root, "doc.txt");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "doc.txt")));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.txt"));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal("doc.txt", conflict.OriginalPath);
        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A web deletion of a node the client never synchronised, reported with a path that a local file the engine never
    /// paired with it holds, leaves that file where it is: it is not the deleted node's copy, so nothing is moved into
    /// recovery and no conflict claims the node's bytes for it.
    /// </summary>
    [Fact]
    public async Task WebDeletionOfANodeNeverPairedLeavesTheFileAtItsPath()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Write("r", "doc.txt", Content("local", 1));
        world.RemoteTree(root).File(world.RemoteTree(root).Root, "doc.txt", Content("web", 1));
        world.WebDelete(root, "doc.txt");
        await world.PassAsync();
        await world.PassAsync();

        Assert.Equal(Content("local", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.txt"), Cancel));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Empty(world.Driver.LocalClient(root.Id).Recoveries.Entries());
        Assert.Equal(Content("local", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.txt")?.Content);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A removal that failed and left the object live leaves no mark of the client's own removal on it, so a later
    /// genuine web deletion of it is guarded like any other; a removal that took effect and lost its answer keeps the mark,
    /// so its echo is still known for the client's own.
    /// </summary>
    /// <remarks>
    /// Both failures are offline errors, and the engine ends its walk of the propagation tree at an offline result, so in
    /// one pass the removal it meets first decides whether the other is tried at all. Each removal has a pass of its own.
    /// </remarks>
    [Fact]
    public async Task FailedRemovalIsOnlyTheClientsOwnWhenItTookEffect()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "live.txt", Content("live", 1));
        world.Write("r", "lost.txt", Content("lost", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var live = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "live.txt")!;
        var lost = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "lost.txt")!;

        world.RemoteClient(root).FailsRemovalOf = id => id == live.Id;
        world.RemoteClient(root).LosesRemovalAnswerOf = id => id == lost.Id;
        File.Delete(Path.Combine(world.RootPath("r"), "lost.txt"));
        await world.PassAsync();

        Assert.Null(world.RemoteTree(root).Find(lost.Id));
        Assert.True(world.Driver!.Journal.Suppressions.IsActive(root.Id, root.Epoch, lost.Id));

        File.Delete(Path.Combine(world.RootPath("r"), "live.txt"));
        await world.PassAsync();

        Assert.NotNull(world.RemoteTree(root).Find(live.Id));
        Assert.False(world.Driver.Journal.Suppressions.IsActive(root.Id, root.Epoch, live.Id));
        Assert.True(world.Driver.Journal.Suppressions.IsActive(root.Id, root.Epoch, lost.Id));
    }

    [Fact]
    public async Task NewChildInAWebDeletedFolderIsKeptAndTheFolderStaysDeleted()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/synced.txt", Content("synced", 1));
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Write("r", "d/new.txt", Content("new", 1));
        world.WebDelete(root, "d");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "create-folder");
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal("d/new.txt", conflict.OriginalPath);
        Assert.Equal(Content("new", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Proton cannot list a folder in Trash, so the copies beneath a web-deleted folder are found through the engine's
    /// pairing: files synchronised and unchanged retire without a conflict, however deep they lie.
    /// </summary>
    [Fact]
    public async Task UnchangedFilesInAWebDeletedFolderRetireWithoutAConflict()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/a.txt", Content("a", 1));
        world.Write("r", "d/sub/b.txt", Content("b", 1));
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.WebDelete(root, "d");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "create-folder" or "write-revision");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Inside a web-deleted folder, only the file edited since it was synchronised is kept in recovery; its siblings,
    /// whose bytes Proton holds in Trash, retire with the folder.
    /// </summary>
    [Fact]
    public async Task OnlyTheEditedFileInAWebDeletedFolderIsKept()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/edited.txt", Content("edited", 1));
        world.Write("r", "d/same.txt", Content("same", 1));
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Write("r", "d/edited.txt", Content("edited", 2, 3000));
        world.WebDelete(root, "d");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal("d/edited.txt", conflict.OriginalPath);
        Assert.Equal(Content("edited", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "create-folder" or "write-revision");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A file renamed locally inside a folder then deleted on the web is matched to its copy by identity rather than by
    /// path, so its unchanged bytes retire without a web-deletion conflict. The rename is a change inside a folder deleted
    /// on the other side, which the engine keeps by restoring the file at the top of the root under a delete-conflict
    /// name; the client records that copy as the engine's conflict, naming where it was.
    /// </summary>
    [Fact]
    public async Task FileRenamedLocallyInAWebDeletedFolderIsMatchedByIdentity()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/before.txt", Content("moved", 1));
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        File.Move(Path.Combine(world.RootPath("r"), "d/before.txt"), Path.Combine(world.RootPath("r"), "d/after.txt"));
        world.WebDelete(root, "d");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        var copy = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(EngineConflictRecorder.ConflictKind, copy.Kind);
        Assert.StartsWith("d/", copy.OriginalPath, StringComparison.Ordinal);
        Assert.DoesNotContain('/', copy.RecoveryPath);
        Assert.Contains("(# Delete conflict ", copy.RecoveryPath, StringComparison.Ordinal);
        Assert.Equal(Content("moved", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), copy.RecoveryPath), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// When the copies beneath a web-deleted folder cannot be read, nothing beneath it is removed or kept in recovery
    /// until they can, rather than every file being treated as having no copy or as safely held.
    /// </summary>
    [Fact]
    public async Task FolderDeletionWaitsWhileItsCopiesCannotBeRead()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/a.txt", Content("a", 1));
        world.Write("r", "other.txt", Content("other", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.Inspector(root).NodesUnreadable = true;
        world.WebDelete(root, "d");
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "d/a.txt"), Cancel));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));

        world.Inspector(root).NodesUnreadable = false;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A file renamed while its folder's deletion waits for its copies to be readable is still found by what it was paired
    /// with, so its bytes are not taken for ones found nowhere else.
    /// </summary>
    [Fact]
    public async Task AFileRenamedWhileItsFoldersDeletionWaitsIsStillPaired()
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("d/a.txt", Content("a", 1)), ("other.txt", Content("other", 1)));
        world.Inspector(root).NodesUnreadable = true;
        world.WebDelete(root, "d");
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);

        File.Move(Path.Combine(world.RootPath("r"), "d/a.txt"), Path.Combine(world.RootPath("r"), "d/b.txt"));
        world.Inspector(root).NodesUnreadable = false;
        await DriverSteps.SettleAsync(world);

        Assert.DoesNotContain(world.Driver!.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == DeletionGuard.ConflictKind);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task UneditedFileDeletedOnTheWebLeavesNoConflict()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "plain.txt", Content("plain", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.WebDelete(root, "plain.txt");
        await world.PassAsync();

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "plain.txt")));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Empty(world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task DeletionThatCannotBeConfirmedRemovesNothingUntilItCanBe()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "maybe.txt", Content("maybe", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.Inspector(root).Unreadable = true;
        world.WebDelete(root, "maybe.txt");
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));

        world.Inspector(root).Unreadable = false;
        await world.PassAsync();
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));
    }

    /// <summary>
    /// While a deletion cannot be confirmed, the changes Proton reports after it stay unread at the feed instead of
    /// gathering in memory behind the held batch, and once the deletion is confirmed they are read and applied in order.
    /// </summary>
    [Fact]
    public async Task ChangesBehindAHeldDeletionWaitAtTheFeed()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "maybe.txt", Content("maybe", 1));
        world.Write("r", "later.txt", Content("later", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.Inspector(root).Unreadable = true;
        world.WebDelete(root, "maybe.txt");
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);
        world.WebEdit(root, "later.txt", Content("later", 2));
        world.WebEdit(root, "later.txt", Content("later", 3));
        var waiting = world.Events(root).PendingBatches;
        await world.PassAsync();
        await world.PassAsync();

        Assert.True(waiting >= 2, $"{waiting} batches reported");
        Assert.Equal(waiting, world.Events(root).PendingBatches);
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));

        world.Inspector(root).Unreadable = false;
        await world.PassAsync();
        await world.PassAsync();

        Assert.Equal(0, world.Events(root).PendingBatches);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));
        Assert.Equal(Content("later", 3), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "later.txt"), Cancel));
    }

    /// <summary>
    /// A fault in the driver's own work between the engine's runs, here a pairing walk refused because the deleted folder
    /// grew deeper than the 512 directories any local walk descends, fails that root alone: the deletion stays held with
    /// the root's files in place, the other root synchronises in the same pass, and the pass returns rather than ending
    /// the service.
    /// </summary>
    [Fact]
    public async Task AFaultWhilePairingAHeldDeletionFailsThatRootAlone()
    {
        await using var world = new DriverWorld();
        var failing = world.Register("a");
        var healthy = world.Register("b");
        world.Write("a", "f/x.txt", Content("x", 1));
        world.Write("b", "b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        var deep = string.Join('/', ["f", .. Enumerable.Repeat("n", 512)]);
        world.Driver!.DeletionGuardPairing += rootId =>
        {
            if (rootId == failing.Id)
            {
                Directory.CreateDirectory(Path.Combine(world.RootPath("a"), deep));
            }
        };
        world.WebDelete(failing, "f");
        world.Write("b", "new.txt", Content("new", 1));
        var statuses = await world.PassAsync();

        var failed = statuses.Single(status => status.RootId == failing.Id);
        Assert.Equal(RootState.Failed, failed.State);
        Assert.Contains("nested more than 512 folders", failed.Reason, StringComparison.Ordinal);
        Assert.Equal(RootState.UpToDate, statuses.Single(status => status.RootId == healthy.Id).State);
        Assert.Contains("new.txt", world.RemoteTree(healthy).Snapshot().Keys);
        Assert.Equal(Content("x", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("a"), "f/x.txt"), Cancel));
    }

    /// <summary>
    /// A stop reaches the read that confirms a web deletion. The engine stops waiting for its reading of the feed at a stop
    /// without ending it, so a read Proton leaves hanging would otherwise run on into the service's shutdown until the
    /// request times out; the deletion stays held until it can be confirmed.
    /// </summary>
    [Fact]
    public async Task AStopEndsAHangingConfirmationOfAWebDeletion()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "maybe.txt", Content("maybe", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "maybe.txt")!;

        var inspector = world.Inspector(root);
        using var released = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inspector.StallReleased = released.Token;
        inspector.BeforeNodeAnswer = id =>
        {
            if (id == node.Id)
            {
                asked.TrySetResult();
            }
        };
        inspector.StallsFor = id => id == node.Id;
        world.WebDelete(root, "maybe.txt");

        await SuppressionTests.StopDuringTheReadAsync(world, inspector, asked.Task, released);
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));

        inspector.StallsFor = null;
        await world.PassAsync();
        await world.PassAsync();
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "maybe.txt")));
        Assert.Equal(0, world.Events(root).PendingBatches);
    }

    /// <summary>
    /// A local edit made while a web deletion cannot be confirmed is not sent, because sending it to a node already in
    /// Trash would recreate the deleted file; once the deletion is confirmed, the path goes and the edit stays in recovery.
    /// </summary>
    [Fact]
    public async Task EditDuringAnUnconfirmableWebDeletionSendsNothingUntilItSettles()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "doc.txt", Content("doc", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Inspector(root).Unreadable = true;
        world.Write("r", "doc.txt", Content("doc", 2, 3000));
        world.WebDelete(root, "doc.txt");
        await world.PassAsync();
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.txt"), Cancel));

        world.Inspector(root).Unreadable = false;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "doc.txt")));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task CreateWhoseAnswerIsLostEndsAsOneRemoteObject()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) => operation == "create-file" && path == "lost.txt" && !lost && (lost = true);
        await world.StartDriverAsync();
        world.Write("r", "lost.txt", Content("lost", 1));

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.True(lost);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteTree(root).Snapshot().Keys);
        var adopted = Assert.Single(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Adopted);
        Assert.Equal(
            Convert.ToHexStringLower(DriveLinux.Testing.Sha1.Of(Content("lost", 1))),
            world.Driver.Journal.Attempts.ContentDigest(adopted.AttemptId));
    }

    /// <summary>
    /// A create whose answer is lost after its commit, and whose new node the remote's change feed then reports as
    /// Proton's feed reports every new node, still ends as one object on each side: the feed's entry for the node of an
    /// uncertain create is held back, so the engine never takes its own upload for another file at the same name and the
    /// retried create adopts it.
    /// </summary>
    [Fact]
    public async Task CreateWhoseAnswerIsLostAndWhichTheFeedReportsEndsAsOneObject()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "lost.txt" || lost)
            {
                return false;
            }

            lost = true;
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();
        world.Write("r", "lost.txt", Content("lost", 1));

        var state = RootState.Pending;
        for (var pass = 0; pass < 6 && state != RootState.UpToDate; pass++)
        {
            state = Assert.Single(await world.PassAsync()).State;
        }

        Assert.True(lost);
        Assert.Equal(RootState.UpToDate, state);
        Assert.Equal(["lost.txt"], world.LocalSnapshot("r").Keys);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Adopted);
    }

    /// <summary>
    /// A create whose answer is lost after its commit, and whose local file is deleted before the engine retries it, is
    /// never left waiting for a retry that cannot come: once the engine settles, the node is released to its view, handed
    /// to the event source rather than the root being read whole, and both sides agree, with no clash copy and no attempt
    /// left uncertain, whichever of the retry and the deletion the engine meets first.
    /// </summary>
    [Fact]
    public async Task CreateWhoseAnswerIsLostAndWhoseFileIsDeletedIsNotLeftInLimbo()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "gone.txt" || lost)
            {
                return false;
            }

            lost = true;
            File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();
        await world.PassAsync();
        var delivered = world.Events(root).WholeReadsDelivered;
        world.Write("r", "gone.txt", Content("gone", 1));

        var seen = new List<string>();
        for (var pass = 0; pass < 8 && (world.Driver!.Journal.Attempts.UncertainForRoot(root.Id).Count > 0 || world.LocalSnapshot("r").Count != world.RemoteTree(root).Snapshot().Count || !lost); pass++)
        {
            seen.AddRange((await world.PassAsync()).Select(status => $"{status.State} {status.Reason} [{string.Join(", ", status.Failures.Select(failure => $"{failure.Path} {failure.Code}"))}]"));
        }

        await world.PassAsync();
        Assert.True(lost);
        Assert.True(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id).Count == 0, string.Join(" | ", seen));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.True(world.LocalSnapshot("r").Count <= 1);
        Assert.Equal(delivered, world.Events(root).WholeReadsDelivered);
        Assert.True(world.Events(root).HandOverBatches > 0, string.Join(" | ", seen));
    }

    /// <summary>
    /// A released create is recorded in the verifier's place as well as handed over, and is read again only once the pass
    /// after its release has run. A stop that loses the hand-over, as a real source's memory is lost, leaves it to the
    /// place, whose reading after the restart hands it over again, so both sides agree with no whole read, and the reading
    /// after that confirms it.
    /// </summary>
    [Fact]
    public async Task AReleasedCreateWhoseHandOverAStopLostIsHandedOverAgainAfterTheRestart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "gone.txt" || lost)
            {
                return false;
            }

            lost = true;
            File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();
        await world.PassAsync();
        var delivered = world.Events(root).WholeReadsDelivered;
        world.Write("r", "gone.txt", Content("gone", 1));
        for (var pass = 0; pass < 8 && world.Events(root).AwaitingHandOver == 0; pass++)
        {
            await world.PassAsync();
        }

        var tree = world.RemoteTree(root);
        var released = Assert.Single(world.Driver!.VerifierFor(root.Id)!.Place.Candidates());
        Assert.Equal((tree.FindPath(tree.Root, "gone.txt")!.Id, VerifierCandidateKind.OnProtonOnly), (released.Id, released.Kind));
        Assert.Equal(new VerifierReadAgain(0, 0, 0, 0), await world.Driver.HandOverAsync(root.Id, Cancel));

        await world.StopDriverAsync();
        world.Events(root).LoseMemory();
        await world.StartFromStateAsync(world.StateDirectory);
        await world.PassAsync();
        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), await world.Driver!.HandOverAsync(root.Id, Cancel));
        for (var pass = 0; pass < 6 && world.LocalSnapshot("r").Count != tree.Snapshot().Count; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(tree.Snapshot(), world.LocalSnapshot("r"));
        Assert.Equal(new VerifierReadAgain(1, 0, 0, 0), await world.Driver.HandOverAsync(root.Id, Cancel));
        Assert.Empty(world.Driver.VerifierFor(root.Id)!.Place.Candidates());
        Assert.Equal(delivered, world.Events(root).WholeReadsDelivered);
        Assert.Empty(world.Driver.Journal.Attempts.UncertainForRoot(root.Id));
    }

    /// <summary>
    /// Where the event source takes no hand-over, a create released after its answer was lost and its file deleted asks
    /// for a whole read instead, and a read of its own, since the read a run ended is over before the release asks: both
    /// sides agree with no attempt left uncertain and nothing handed over.
    /// </summary>
    [Fact]
    public async Task CreateWhoseAnswerIsLostIsReadWholeWhereTheSourceTakesNoHandOver()
    {
        await using var world = new DriverWorld { EventsTakeNoHandOver = true };
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "gone.txt" || lost)
            {
                return false;
            }

            lost = true;
            File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();
        await world.PassAsync();
        var delivered = world.Events(root).WholeReadsDelivered;
        world.Write("r", "gone.txt", Content("gone", 1));

        for (var pass = 0; pass < 8 && (world.Driver!.Journal.Attempts.UncertainForRoot(root.Id).Count > 0 || world.LocalSnapshot("r").Count != world.RemoteTree(root).Snapshot().Count || !lost); pass++)
        {
            await world.PassAsync();
        }

        await world.PassAsync();
        Assert.True(lost);
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.True(world.Events(root).WholeReadsDelivered > delivered);
        Assert.Equal(0, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// Where the event source takes no hand-over, a folder create whose answer is lost and whose local folder is deleted
    /// reaches the engine's view through a whole read of its own: both sides agree, with nothing uncertain, no conflict
    /// copy and nothing handed over.
    /// </summary>
    [Fact]
    public async Task FolderCreateWhoseAnswerIsLostIsReadWholeWhereTheSourceTakesNoHandOver()
    {
        await using var world = new DriverWorld { EventsTakeNoHandOver = true };
        var root = world.Register("r");
        world.Write("r", "p/keep.txt", Content("keep", 1));
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "p", "f"));
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-folder" || path != "p/f" || lost)
            {
                return false;
            }

            lost = true;
            Directory.Delete(Path.Combine(world.RootPath("r"), "p", "f"));
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();

        await PassUntilSettledAsync(world, root);

        Assert.True(lost);
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Empty(ConflictMarked(world));
        Assert.Equal(0, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// Where the event source takes no hand-over, a create Proton answered with a node it does not hold reads the root whole
    /// instead: the file leaves the root for the recovery area, both sides agree, no conflict is opened, nothing fails after
    /// and nothing is handed over.
    /// </summary>
    [Fact]
    public async Task ACommitProtonAnsweredWithANodeItDoesNotHoldIsReadWholeWhereTheSourceTakesNoHandOver()
    {
        await using var world = new DriverWorld { EventsTakeNoHandOver = true };
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var lost = false;
        world.CrashWhen = point =>
        {
            if (!lost && point == "remote:create-file:after:kept.txt")
            {
                lost = true;
                var tree = world.RemoteTree(root);
                var node = tree.FindPath(tree.Root, "kept.txt")!;
                tree.Remove(node);
                tree.Purge(node);
            }

            return false;
        };
        var delivered = world.Events(root).WholeReadsDelivered;
        world.Write("r", "kept.txt", Content("kept", 1));

        Assert.Single(await world.PassAsync());
        for (var pass = 0; pass < 6 && world.LocalSnapshot("r").ContainsKey("kept.txt"); pass++)
        {
            await world.PassAsync();
        }

        var settled = Assert.Single(await world.PassAsync());

        Assert.True(lost);
        Assert.Empty(settled.Failures);
        Assert.Equal(world.RemoteTree(root).Snapshot(), world.LocalSnapshot("r"));
        Assert.Equal("kept.txt", Assert.Single(world.Driver!.LocalClient(root.Id).Recoveries.Entries()).Manifest.OriginalPath);
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.True(world.Events(root).WholeReadsDelivered > delivered);
        Assert.Equal(0, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// A create Proton answered with a node it does not hold is reported failing once, and its node is handed to the event
    /// source instead of the root being read whole: the file leaves the root for the recovery area as a whole read leaves
    /// it, both sides agree, no conflict is opened, nothing fails after, and no whole read is delivered.
    /// </summary>
    [Fact]
    public async Task ACommitProtonAnsweredWithANodeItDoesNotHoldIsHandedOverNotReadWhole()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var lost = false;
        world.CrashWhen = point =>
        {
            if (!lost && point == "remote:create-file:after:kept.txt")
            {
                lost = true;
                var tree = world.RemoteTree(root);
                var node = tree.FindPath(tree.Root, "kept.txt")!;
                tree.Remove(node);
                tree.Purge(node);
            }

            return false;
        };
        var delivered = world.Events(root).WholeReadsDelivered;
        world.Write("r", "kept.txt", Content("kept", 1));

        var first = Assert.Single(await world.PassAsync());
        Assert.Contains(first.Failures, failure => failure.Path == "kept.txt" && failure.Code == Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.IntegrityFailure);
        for (var pass = 0; pass < 6 && world.LocalSnapshot("r").ContainsKey("kept.txt"); pass++)
        {
            await world.PassAsync();
        }

        var settled = Assert.Single(await world.PassAsync());

        Assert.True(lost);
        Assert.Empty(settled.Failures);
        Assert.Equal(world.RemoteTree(root).Snapshot(), world.LocalSnapshot("r"));
        Assert.Equal("kept.txt", Assert.Single(world.Driver!.LocalClient(root.Id).Recoveries.Entries()).Manifest.OriginalPath);
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(delivered, world.Events(root).WholeReadsDelivered);
        Assert.True(world.Events(root).HandOverBatches > 0);
    }

    [Fact]
    public async Task CreateLeftUncertainAcrossARestartIsAdoptedNotRepeated()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation == "create-file" && path == "lost.txt" && !lost)
            {
                lost = true;
                world.Inspector(root).Unreadable = true;
                return true;
            }

            return false;
        };
        await world.StartDriverAsync();
        world.Write("r", "lost.txt", Content("lost", 1));
        await world.PassAsync();
        Assert.Contains(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Uncertain);

        await world.RestartDriverAsync();
        world.Inspector(root).Unreadable = false;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteTree(root).Snapshot().Keys);
        Assert.Contains(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Adopted);
    }

    [Fact]
    public async Task NodeThatIsNotTheAttemptsOwnStaysAGenuineNameClash()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation == "create-file" && path == "clash.txt" && !lost)
            {
                lost = true;
                var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "clash.txt")!;
                node.AttemptId = "another-client";
                world.PublishCreated(root, node);
                return true;
            }

            return false;
        };
        await world.StartDriverAsync();
        world.Write("r", "clash.txt", Content("clash", 1));

        await world.PassAsync();

        Assert.Equal(2, world.RemoteTree(root).Snapshot().Keys.Count(path => path.StartsWith("clash", StringComparison.Ordinal)));
        Assert.Contains(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.NotCommitted);
        Assert.DoesNotContain(world.Driver.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Adopted);
    }

    [Fact]
    public async Task FolderCreateWhoseAnswerIsLostEndsAsOneFolder()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) => operation == "create-folder" && path == "f" && !lost && (lost = true);
        await world.StartDriverAsync();
        world.Write("r", "f/inside.txt", Content("inside", 1));

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.True(lost);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Equal(2, world.RemoteTree(root).Snapshot().Count);
    }

    /// <summary>
    /// A folder create whose answer is lost and stays uncertain across a restart is met by the whole read that follows the
    /// start rather than by Proton's feed: the listing leaves the empty folder out, so the retried create adopts it and both
    /// sides hold one folder, with no clash copy.
    /// </summary>
    [Fact]
    public async Task FolderCreateLeftUncertainAcrossARestartIsAdoptedNotCopied()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation == "create-folder" && path == "f" && !lost)
            {
                lost = true;
                world.Inspector(root).Unreadable = true;
                return true;
            }

            return false;
        };
        await world.StartDriverAsync();
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "f"));
        await world.PassAsync();
        Assert.Contains(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Uncertain && attempt.Kind == AttemptKind.CreateFolder);

        await world.RestartDriverAsync();
        world.Inspector(root).Unreadable = false;
        await PassUntilSettledAsync(world, root);

        Assert.Empty(ConflictMarked(world));
        Assert.DoesNotContain(world.RemoteTree(root).Root.Children, child => child.Name.Contains("(# ", StringComparison.Ordinal));
        Assert.Equal(FolderOnly, world.RemoteTree(root).Snapshot().Keys);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
    }

    /// <summary>
    /// A folder create whose answer is lost after Proton made the folder, and whose retry cannot read Proton, stays uncertain
    /// into the next pass; when that pass begins with a whole read of the remote, the folder is adopted rather than copied.
    /// The whole read lists the folder before the retried create runs, and the folder is still empty, so the listing leaves
    /// it out until the retry adopts it by name.
    /// </summary>
    [Fact]
    public async Task FolderCreateLeftUncertainWhenTheRemoteIsReadWholeIsAdoptedNotCopied()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation == "create-folder" && path == "f" && !lost)
            {
                lost = true;
                world.Inspector(root).Unreadable = true;
                return true;
            }

            return false;
        };
        await world.StartDriverAsync();
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "f"));
        await world.PassAsync();
        Assert.Contains(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State == AttemptState.Uncertain && attempt.Kind == AttemptKind.CreateFolder);

        world.Inspector(root).Unreadable = false;
        world.Driver!.Admit("reconcile", root.Id, "reconcile-reads-whole", "{}", "test", expectedGeneration: null);
        await PassUntilSettledAsync(world, root);

        Assert.Empty(ConflictMarked(world));
        Assert.DoesNotContain(world.RemoteTree(root).Root.Children, child => child.Name.Contains("(# ", StringComparison.Ordinal));
        Assert.Equal(FolderOnly, world.RemoteTree(root).Snapshot().Keys);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
    }

    /// <summary>
    /// A folder create whose answer is lost after Proton made the folder, whose new node the feed then reports, and whose
    /// parent is deleted locally before the engine retries it, leaves no conflict copy on either side: the folder is still
    /// empty, so it is the client's own unfinished work, kept out of the engine's view until the parent goes to Trash with it.
    /// </summary>
    [Fact]
    public async Task FolderCreateWhoseAnswerIsLostAndWhoseParentIsDeletedLeavesNoConflictCopy()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "p/keep.txt", Content("keep", 1));
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "p", "f"));
        var lost = LoseTheFolderCreateAndDeleteItsParent(world, root, fill: false);
        await world.StartDriverAsync();

        await PassUntilSettledAsync(world, root);

        Assert.True(lost());
        Assert.Empty(world.LocalSnapshot("r"));
        Assert.Empty(world.RemoteTree(root).Snapshot());
        Assert.Empty(ConflictMarked(world));
        Assert.DoesNotContain(world.RemoteTree(root).Root.Children, child => child.Name.Contains("(# ", StringComparison.Ordinal));
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
    }

    /// <summary>
    /// The same lost folder create, but with a file someone else put into the folder before its parent was deleted locally,
    /// is kept by the engine as a delete-conflict copy holding that file, on both sides, and the copy is recorded as a
    /// conflict: a folder holding content is never hidden, whoever made it.
    /// </summary>
    [Fact]
    public async Task FolderCreateWhoseAnswerIsLostAndWhichSomeoneFillsIsKeptAsAConflict()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "p/keep.txt", Content("keep", 1));
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "p", "f"));
        var lost = LoseTheFolderCreateAndDeleteItsParent(world, root, fill: true);
        await world.StartDriverAsync();

        await PassUntilSettledAsync(world, root);

        Assert.True(lost());
        var copy = Assert.Single(world.LocalSnapshot("r").Keys, path => path.EndsWith("/theirs.txt", StringComparison.Ordinal));
        Assert.Contains("(# Delete conflict ", copy, StringComparison.Ordinal);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(EngineConflictRecorder.ConflictKind, conflict.Kind);
        Assert.StartsWith(conflict.RecoveryPath + "/", copy, StringComparison.Ordinal);
    }

    /// <summary>
    /// A folder create whose answer is lost and whose local folder alone is deleted before the engine retries it is never
    /// left uncertain: once the engine settles, the folder is released to its view, and both sides agree with no conflict copy.
    /// </summary>
    [Fact]
    public async Task FolderCreateWhoseAnswerIsLostAndWhoseFolderIsDeletedIsNotLeftInLimbo()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "p/keep.txt", Content("keep", 1));
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "p", "f"));
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-folder" || path != "p/f" || lost)
            {
                return false;
            }

            lost = true;
            Directory.Delete(Path.Combine(world.RootPath("r"), "p", "f"));
            world.PublishCreated(root, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!);
            return true;
        };
        await world.StartDriverAsync();

        await PassUntilSettledAsync(world, root);

        Assert.True(lost);
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Empty(ConflictMarked(world));
        Assert.DoesNotContain(world.RemoteTree(root).Root.Children, child => child.Name.Contains("(# ", StringComparison.Ordinal));
    }

    /// <summary>Every local file or folder of root r whose name carries a conflict marker, folders included.</summary>
    private static string[] ConflictMarked(DriverWorld world) =>
        [.. Directory.GetFileSystemEntries(world.RootPath("r"), "*", SearchOption.AllDirectories).Where(entry => Path.GetFileName(entry).Contains("(# ", StringComparison.Ordinal))];

    /// <summary>
    /// Loses the answer to the create of p/f after Proton made it, publishes the new folder as Proton's feed does, optionally
    /// lets someone else put theirs.txt into it, and deletes the local p before the engine can retry; returns whether it ran.
    /// </summary>
    private static Func<bool> LoseTheFolderCreateAndDeleteItsParent(DriverWorld world, RegisteredRoot root, bool fill)
    {
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) =>
        {
            if (operation != "create-folder" || path != "p/f" || lost)
            {
                return false;
            }

            lost = true;
            var folder = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!;
            if (fill)
            {
                world.RemoteTree(root).File(folder, "theirs.txt", Content("theirs", 1));
            }

            Directory.Delete(Path.Combine(world.RootPath("r"), "p"), recursive: true);
            world.PublishCreated(root, folder);
            return true;
        };
        return () => lost;
    }

    private static async Task PassUntilSettledAsync(DriverWorld world, RegisteredRoot root)
    {
        for (var pass = 0; pass < 10; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            if (status.State == RootState.UpToDate && world.Driver!.Journal.Attempts.UncertainForRoot(root.Id).Count == 0
                && world.LocalSnapshot("r").Count == world.RemoteTree(root).Snapshot().Count)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task RevisionWhoseAnswerIsLostIsNotWrittenTwice()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var lost = false;
        world.RemoteClientReady += client => client.LoseResponseAfterCommit = (operation, path) => operation == "write-revision" && path == "e.txt" && !lost && (lost = true);
        await world.StartDriverAsync();
        world.Write("r", "e.txt", Content("e", 1));
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Write("r", "e.txt", Content("e", 2, 2500));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.True(lost);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteEffects(root), effect => effect.Operation == "write-revision");
    }
}
