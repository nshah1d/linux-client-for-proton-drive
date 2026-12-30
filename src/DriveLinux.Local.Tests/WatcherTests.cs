using DriveLinux.Local.Native;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The inotify source over real directories: what each change is reported as, the identities the entries carry, and
/// every condition that turns into a full re-read.
/// </summary>
public sealed class WatcherTests
{
    /// <summary>What a root reports when the kernel refuses another watch names the setting that would let it be watched whole.</summary>
    [Theory]
    [InlineData(65536L, "65536")]
    [InlineData(null, "unknown")]
    public void TheWatchLimitBeingReachedSaysWhatToRaise(long? limit, string shown)
    {
        var reported = InotifyEventLog.WatchLimitReached(limit);

        Assert.Contains($"limit of {shown} folder watches", reported, StringComparison.Ordinal);
        Assert.Contains("fs.inotify.max_user_watches", reported, StringComparison.Ordinal);
    }

    /// <summary>
    /// The walk that asks whether one directory lies beneath another follows the watcher's parent map; a map that loops
    /// ends it, and a directory in the loop lies beneath nothing outside it.
    /// </summary>
    [Fact]
    public async Task AParentMapThatLoopsEndsTheWalk()
    {
        var parents = new Dictionary<long, long> { [2] = 3, [3] = 2, [4] = 1 };
        long? Parent(long id) => parents.TryGetValue(id, out var parent) ? parent : null;

        var looping = Task.Run(() => InotifyEventLog.Descends(2, 5, rootId: 1, parents.Count, Parent), TestContext.Current.CancellationToken);
        var ended = await Task.WhenAny(looping, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.True(ended == looping, "the walk over a looping parent map never ended");
        Assert.False(await looping);
        Assert.True(InotifyEventLog.Descends(4, 1, rootId: 1, parents.Count, Parent));
        Assert.True(InotifyEventLog.Descends(3, 2, rootId: 1, parents.Count, Parent));
        Assert.False(InotifyEventLog.Descends(4, 2, rootId: 1, parents.Count, Parent));
    }

    [Fact]
    public async Task StartWatchesEveryDirectoryAndAsksForAReRead()
    {
        using var tree = new TestTree();
        tree.Write("a/b/f.txt", "f");
        tree.Write("c/g.txt", "g");
        using var watcher = Started(tree, out var batches);

        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(Assert.Single(batches)).ChangeType);
        Assert.Null(watcher.Degraded);
        Assert.Equal(4, watcher.WatchCount);
        await ReadAllAsync(tree);
        Assert.Empty(await DrainAsync(watcher, batches));
    }

    [Fact]
    public async Task NewFileCarriesItsIdentityParentAndRevision()
    {
        using var tree = new TestTree();
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Write("x.txt", "content");
        var entry = Assert.Single(await DrainAsync(watcher, batches));

        var info = await tree.FileInfoAsync("x.txt");
        Assert.Equal(EventLogChangeType.ChangedOrMoved, entry.ChangeType);
        Assert.Equal(info.Id, entry.Id);
        Assert.Equal(tree.RootId, entry.ParentId);
        Assert.Equal("x.txt", entry.Name);
        Assert.Equal((null, 7L), (entry.Size, entry.SizeOnStorage));
        Assert.Equal(info.RevisionId, entry.RevisionId);
        Assert.NotNull(entry.RevisionId);
    }

    /// <summary>An edit that keeps both size and modification time is still a new revision.</summary>
    [Fact]
    public async Task EditKeepingSizeAndTimeChangesTheRevision()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        PinTime(tree.Full("f.txt"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = await tree.FileInfoAsync("f.txt");

        StealthEdit(tree.Full("f.txt"), "bbbb");
        var entry = Assert.Single(await DrainAsync(watcher, batches));

        Assert.Equal(before.Id, entry.Id);
        Assert.Equal(before.Size, entry.SizeOnStorage);
        Assert.Equal(before.LastWriteTimeUtc, entry.LastWriteTimeUtc);
        Assert.NotEqual(before.RevisionId, entry.RevisionId);
        Assert.Equal(entry.RevisionId, (await tree.FileInfoAsync("f.txt")).RevisionId);
    }

    /// <summary>
    /// A synchronised file renamed keeps its identity and revision: its digest, recorded when it was uploaded, proves the
    /// content unchanged although the rename moved its status change time.
    /// </summary>
    [Fact]
    public async Task RenameKeepsIdentityAndRevisionAndReportsNoDeletion()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        tree.Write("d/keep.txt", "k");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var uploaded = await UploadedRevisionAsync(tree, "f.txt");
        var before = await tree.FileInfoAsync("f.txt");
        var directory = await tree.DirectoryInfoAsync("d");
        Assert.Equal(uploaded, before.RevisionId);

        File.Move(tree.Full("f.txt"), tree.Full("d/g.txt"));
        var entry = Assert.Single(await DrainAsync(watcher, batches));

        Assert.Equal(EventLogChangeType.ChangedOrMoved, entry.ChangeType);
        Assert.Equal(before.Id, entry.Id);
        Assert.Equal(directory.Id, entry.ParentId);
        Assert.Equal("d/g.txt", entry.Path);
        Assert.Equal(before.RevisionId, entry.RevisionId);
    }

    [Fact]
    public async Task DeletionReportsTheIdentityLastSeenAtTheName()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = await tree.FileInfoAsync("f.txt");

        File.Delete(tree.Full("f.txt"));
        var entry = Assert.Single(await DrainAsync(watcher, batches));

        Assert.Equal(EventLogChangeType.DeletedOrMovedFrom, entry.ChangeType);
        Assert.Equal(before.Id, entry.Id);
        Assert.Equal(tree.RootId, entry.ParentId);
        Assert.Equal("f.txt", entry.Path);
    }

    [Fact]
    public async Task SaveByRenameReportsTheOldObjectAwayBeforeTheNewOne()
    {
        using var tree = new TestTree();
        tree.Write("doc.txt", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = await tree.FileInfoAsync("doc.txt");

        tree.Write("doc.txt.new", "two!");
        File.Move(tree.Full("doc.txt.new"), tree.Full("doc.txt"), overwrite: true);
        var entries = await DrainAsync(watcher, batches);

        var after = await tree.FileInfoAsync("doc.txt");
        Assert.Collection(
            entries,
            away => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, before.Id), (away.ChangeType, away.Id)),
            arrived => Assert.Equal((EventLogChangeType.ChangedOrMoved, after.Id, "doc.txt"), (arrived.ChangeType, arrived.Id, arrived.Name)));
    }

    /// <summary>
    /// A new directory is watched from its first report. A file written in it before its first listing is left to that
    /// listing, which the engine runs for every new directory; once the directory is listed, a file written there is
    /// reported by the watcher with the directory as its parent.
    /// </summary>
    [Fact]
    public async Task NewDirectoryIsWatchedFromItsFirstReport()
    {
        using var tree = new TestTree();
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        Directory.CreateDirectory(tree.Full("d"));
        var created = Assert.Single(await DrainAsync(watcher, batches));
        Assert.True(created.Attributes.HasFlag(FileAttributes.Directory));
        Assert.Equal(2, watcher.WatchCount);

        tree.Write("d/early.txt", "e");
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.Contains(await tree.ListAsync(await tree.DirectoryInfoAsync("d")), child => child.Name == "early.txt");

        tree.Write("d/x.txt", "x");
        var inside = Assert.Single(await DrainAsync(watcher, batches));
        Assert.Equal(created.Id, inside.ParentId);
        Assert.Equal("d/x.txt", inside.Path);
    }

    [Fact]
    public async Task MovedDirectoryKeepsReportingFromItsNewPlace()
    {
        using var tree = new TestTree();
        tree.Write("a/b/f.txt", "f");
        Directory.CreateDirectory(tree.Full("c"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var moved = await tree.DirectoryInfoAsync("a/b");
        var destination = await tree.DirectoryInfoAsync("c");

        Directory.Move(tree.Full("a/b"), tree.Full("c/b"));
        var entry = Assert.Single(await DrainAsync(watcher, batches));
        Assert.Equal((moved.Id, destination.Id, "c/b"), (entry.Id, entry.ParentId, entry.Path));

        tree.Write("c/b/y.txt", "y");
        var inside = Assert.Single(await DrainAsync(watcher, batches));
        Assert.Equal((moved.Id, "c/b/y.txt"), (inside.ParentId, inside.Path));
    }

    [Fact]
    public async Task DeletedTreeReportsItsObjectsAwayWithoutAReRead()
    {
        using var tree = new TestTree();
        tree.Write("a/b/f.txt", "f");
        tree.Write("a/g.txt", "g");
        tree.Write("keep.txt", "k");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var top = await tree.DirectoryInfoAsync("a");

        Directory.Delete(tree.Full("a"), recursive: true);
        var entries = await DrainAsync(watcher, batches);

        Assert.All(entries, entry => Assert.Equal(EventLogChangeType.DeletedOrMovedFrom, entry.ChangeType));
        Assert.Contains(entries, entry => entry.Id == top.Id);
        Assert.Equal(1, watcher.WatchCount);
    }

    [Fact]
    public async Task DirectoryMovedOutOfTheRootStopsBeingWatched()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var gone = await tree.DirectoryInfoAsync("a");

        Directory.Move(tree.Full("a"), Path.Combine(tree.Container, "outside"));
        var entry = Assert.Single(await DrainAsync(watcher, batches));
        Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, gone.Id), (entry.ChangeType, entry.Id));

        File.WriteAllText(Path.Combine(tree.Container, "outside", "later.txt"), "never reported");
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.Equal(1, watcher.WatchCount);
    }

    [Fact]
    public async Task EngineTemporaryNamesAndTheRecoveryAreaAreNotReported()
    {
        using var tree = new TestTree();
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Write(".~doc.txt-Temp-abc.tmp", "partial");
        Directory.CreateDirectory(tree.Full(RecoveryArea.FolderName));

        Assert.Empty(await DrainAsync(watcher, batches));
    }

    /// <summary>A queue that overflowed is never trusted; the watches are placed again and the root re-read.</summary>
    [Fact]
    public async Task OverflowedQueueRebuildsTheWatchesAndAsksForAReRead()
    {
        using var tree = new TestTree();
        tree.Write("d/keep.txt", "k");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        var limit = int.Parse(await File.ReadAllTextAsync("/proc/sys/fs/inotify/max_queued_events", Cancel), System.Globalization.CultureInfo.InvariantCulture);
        for (var index = 0; index <= limit; index++)
        {
            File.Create(tree.Full($"d/f{index}")).Dispose();
        }

        var entries = await DrainAsync(watcher, batches);

        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(entries).ChangeType);
        Assert.Null(watcher.Degraded);
        Assert.Equal(2, watcher.WatchCount);
        await ReadAllAsync(tree);
        tree.Write("d/after.txt", "a");
        Assert.Equal("d/after.txt", Assert.Single(await DrainAsync(watcher, batches)).Path);
    }

    [Fact]
    public async Task RootWiderThanTheWatchLimitIsReReadAndSaysWhy()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        tree.Write("b/g.txt", "g");
        var batches = new List<IReadOnlyCollection<EventLogEntry<long>>>();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, watchLimit: 2);
        watcher.LogEntriesReceived += (_, batch) => batches.Add(batch.Entries);
        watcher.Enable();

        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
        Assert.Contains("limit of 2 folder watches was reached", watcher.Degraded, StringComparison.Ordinal);
        Assert.Equal(0, watcher.WatchCount);

        tree.Write("a/new.txt", "n");
        Assert.Empty(await DrainAsync(watcher, batches));
        watcher.RequestRescan();
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
    }

    [Fact]
    public async Task NamesTheEntriesCannotCarryAskForAReRead()
    {
        using var tree = new TestTree();
        tree.Write("case/Readme.md", "r");
        Directory.CreateDirectory(tree.Full("locked"));
        Directory.CreateDirectory(tree.Full("raw"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Write("case/README.md", "R");
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
        await ReadAllAsync(tree);

        tree.Client.RefusedOpen = path => path == "locked/f.txt" ? Linux.EACCES : null;
        tree.Write("locked/f.txt", "f");
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
        await ReadAllAsync(tree);

        Os.FileWithRawName(tree.Full("raw"), [0x62, 0xFE]);
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
    }

    /// <summary>
    /// A name that collides with another by case asks for a re-read and costs the drain's other names nothing: a directory
    /// created in the same drain is reported and watched, with everything beneath it, and reports from then on.
    /// </summary>
    [Fact]
    public Task ADirectoryCreatedBesideACaseCollisionIsWatched() =>
        ADirectoryCreatedInTheSameDrainIsWatchedAsync(tree => tree.Write("a/F.txt", "F"));

    /// <summary>A name that is not valid UTF-8 costs a directory created in the same drain nothing either.</summary>
    [Fact]
    public Task ADirectoryCreatedBesideAnInvalidNameIsWatched() =>
        ADirectoryCreatedInTheSameDrainIsWatchedAsync(tree => Os.FileWithRawName(tree.Full("a"), [0x62, 0xFE]));

    /// <summary>A file whose open is refused for want of permission costs a directory created in the same drain nothing either.</summary>
    [Theory]
    [InlineData(Linux.EACCES)]
    [InlineData(Linux.EPERM)]
    public Task ADirectoryCreatedBesideAFileThatCannotBeOpenedIsWatched(int refusal) =>
        ADirectoryCreatedInTheSameDrainIsWatchedAsync(tree =>
        {
            tree.Client.RefusedOpen = path => path == "a/locked.txt" ? refusal : null;
            tree.Write("a/locked.txt", "l");
        });

    /// <summary>
    /// A drain that fails part-way loses the events it had read, so the next one places the watches again and asks for a
    /// re-read: a directory created in the failed drain is watched all the same.
    /// </summary>
    [Fact]
    public async Task ADirectoryCreatedInADrainThatFailsIsWatchedByTheNext()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Client.RefusedOpen = path => path == "a/broken.txt" ? Linux.EIO : null;
        tree.Write("a/broken.txt", "b");
        Directory.CreateDirectory(tree.Full("new/inner"));
        await Assert.ThrowsAsync<LinuxCallException>(watcher.GetEventsAsync);

        tree.Client.RefusedOpen = null;
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
        Assert.Equal(4, watcher.WatchCount);
    }

    /// <summary>
    /// A file replaced beside one that cannot be opened is reported as in any drain, the old object away before the new one
    /// arrives. The listing of their directory is refused while the other stands, so nothing else would tell the engine of
    /// it.
    /// </summary>
    [Fact]
    public async Task AFileReplacedBesideOneThatCannotBeOpenedReportsTheOldObjectAwayBeforeTheNewOne()
    {
        using var tree = new TestTree();
        tree.Write("a/x.txt", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = await tree.FileInfoAsync("a/x.txt");

        tree.Client.RefusedOpen = path => path == "a/locked.txt" ? Linux.EACCES : null;
        tree.Write("a/locked.txt", "l");
        var replacement = Path.Combine(tree.Container, "replacement");
        await File.WriteAllTextAsync(replacement, "two", Cancel);
        File.Move(replacement, tree.Full("a/x.txt"), overwrite: true);

        var entries = await DrainAsync(watcher, batches);
        var after = await tree.FileInfoAsync("a/x.txt");
        Assert.NotEqual(before.Id, after.Id);
        Assert.Collection(
            entries,
            gone => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, before.Id), (gone.ChangeType, gone.Id)),
            arrived => Assert.Equal((EventLogChangeType.ChangedOrMoved, after.Id), (arrived.ChangeType, arrived.Id)),
            reread => Assert.Equal(EventLogChangeType.Skipped, reread.ChangeType));
    }

    /// <summary>
    /// A directory moved into one created in the same drain raises no event at its new place, which the watcher does not
    /// watch yet. The walk that watches the new directory meets it there, so it stays watched and keeps reporting.
    /// </summary>
    [Fact]
    public async Task ADirectoryMovedIntoANewOneStaysWatched()
    {
        using var tree = new TestTree();
        tree.Write("a/sub/inner/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        Assert.Equal(4, watcher.WatchCount);

        Directory.CreateDirectory(tree.Full("b"));
        Directory.Move(tree.Full("a/sub"), tree.Full("b/sub"));
        await DrainAsync(watcher, batches);
        Assert.Equal(5, watcher.WatchCount);
        await ReadAllAsync(tree);

        tree.Write("b/sub/inner/x.txt", "x");
        Assert.Equal("b/sub/inner/x.txt", Assert.Single(await DrainAsync(watcher, batches)).Path);
    }

    /// <summary>
    /// A directory moved to a name that cannot be read is missing from its old place and found at no other, so it stays
    /// watched. The next change inside it is met at a path that no longer leads there, which places every watch again.
    /// </summary>
    [Fact]
    public async Task ADirectoryMovedToANameThatCannotBeReadStaysWatched()
    {
        using var tree = new TestTree();
        tree.Write("a/sub/f.txt", "f");
        Directory.CreateDirectory(tree.Full("b"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        Assert.Equal(4, watcher.WatchCount);

        tree.Client.RefusedOpen = path => path == "b/sub" ? Linux.EACCES : null;
        Directory.Move(tree.Full("a/sub"), tree.Full("b/sub"));
        await DrainAsync(watcher, batches);
        Assert.Equal(4, watcher.WatchCount);

        tree.Client.RefusedOpen = null;
        tree.Write("b/sub/x.txt", "x");
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
        await ReadAllAsync(tree);
        tree.Write("b/sub/y.txt", "y");
        Assert.Equal("b/sub/y.txt", Assert.Single(await DrainAsync(watcher, batches)).Path);
    }

    /// <summary>
    /// A file moved into a directory created in the same drain raises no event there, so the drain cannot tell it from one
    /// deleted, and its content baseline stays for the listing of that directory.
    /// </summary>
    [Fact]
    public async Task AFileMovedIntoANewDirectoryKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        Directory.CreateDirectory(tree.Full("new"));
        File.Move(tree.Full("a/f.txt"), tree.Full("new/f.txt"));
        await DrainAsync(watcher, batches);

        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file whose access time is set just before it moves into a new directory is one name with two events in the drain,
    /// and the move among them is what counts, so its content baseline stays.
    /// </summary>
    [Fact]
    public async Task AFileChangedAndThenMovedIntoANewDirectoryKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        File.SetLastAccessTimeUtc(tree.Full("a/f.txt"), DateTime.UtcNow);
        Directory.CreateDirectory(tree.Full("new"));
        File.Move(tree.Full("a/f.txt"), tree.Full("new/f.txt"));
        await DrainAsync(watcher, batches);

        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file moved into a new directory after the drain that finds the directory has read its events, and before that drain
    /// places the watch, leaves only its departure, for the drain that follows. Its content baseline stays there too.
    /// </summary>
    [Fact]
    public async Task AFileMovedIntoANewDirectoryBeforeItsWatchKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        Directory.CreateDirectory(tree.Full("new"));
        var moved = false;
        tree.Client.Observed += (_, name, _, _) =>
        {
            if (name == "new" && !moved)
            {
                moved = true;
                File.Move(tree.Full("a/f.txt"), tree.Full("new/f.txt"));
            }
        };
        Assert.Equal("new", Assert.Single(await DrainAsync(watcher, batches)).Path);
        Assert.True(moved);

        var departure = Assert.Single(await DrainAsync(watcher, batches));

        Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "a/f.txt"), (departure.ChangeType, departure.Path));
        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file moved into a directory the watcher holds and no listing has read is left to that listing, and is not gone, so
    /// its content baseline stays.
    /// </summary>
    [Fact]
    public async Task AFileMovedIntoADirectoryNotYetListedKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");
        Directory.CreateDirectory(tree.Full("new"));
        await DrainAsync(watcher, batches);
        tree.Write("a/other.txt", "o");
        await DrainAsync(watcher, batches);

        File.Move(tree.Full("a/f.txt"), tree.Full("new/f.txt"));
        await DrainAsync(watcher, batches);

        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>A file deleted while nothing hides where it might have gone is forgotten.</summary>
    [Fact]
    public async Task AFileDeletedByItselfIsForgotten()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        File.Delete(tree.Full("a/f.txt"));
        await DrainAsync(watcher, batches);

        Assert.Null(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// Files deleted while a tool makes directories, in the drain that finds one and in the next, are forgotten as any
    /// deleted file is, so what the store holds follows the files and not the churn.
    /// </summary>
    [Fact]
    public async Task FilesDeletedBesideANewDirectoryAreForgotten()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        tree.Write("a/g.txt", "g");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var (first, second) = (await tree.FileInfoAsync("a/f.txt"), await tree.FileInfoAsync("a/g.txt"));

        Directory.CreateDirectory(tree.Full("new"));
        File.Delete(tree.Full("a/f.txt"));
        await DrainAsync(watcher, batches);
        File.Delete(tree.Full("a/g.txt"));
        await DrainAsync(watcher, batches);

        Assert.Null(tree.Client.ContentBaselines.Find(first.Id));
        Assert.Null(tree.Client.ContentBaselines.Find(second.Id));
    }

    /// <summary>A new directory hides where a file moved to for the drain that finds it and the next, and for none after them.</summary>
    [Fact]
    public async Task AFileMovedOutLongAfterADirectoryWasMadeIsForgotten()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");
        Directory.CreateDirectory(tree.Full("new"));
        await DrainAsync(watcher, batches);
        tree.Write("a/other.txt", "o");
        await DrainAsync(watcher, batches);

        File.Move(tree.Full("a/f.txt"), Path.Combine(tree.Container, "f.txt"));
        await DrainAsync(watcher, batches);

        Assert.Null(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file renamed and then given a second name is missing from its old name and met at its new ones under identities of
    /// their own. It is the same file, so its content baseline stays.
    /// </summary>
    [Fact]
    public async Task AFileRenamedAndHardLinkedKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        File.Move(tree.Full("a/f.txt"), tree.Full("a/moved.txt"));
        Os.HardLink(tree.Full("a/moved.txt"), tree.Full("a/second.txt"));
        await DrainAsync(watcher, batches);

        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file missing in a drain that met a name that is not valid UTF-8 may be the one behind that name, so its content
    /// baseline stays as well.
    /// </summary>
    [Fact]
    public async Task AFileMissingBesideAnInvalidNameKeepsItsContentBaseline()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var file = await tree.FileInfoAsync("a/f.txt");

        File.Delete(tree.Full("a/f.txt"));
        Os.FileWithRawName(tree.Full("a"), [0x62, 0xFE]);
        await DrainAsync(watcher, batches);

        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// A file written in a directory that then leaves went with it, so it is not reported away by itself: the directory's
    /// departure is, with a re-read that finds the file if the directory is still in the root, and its content baseline stays.
    /// </summary>
    [Fact]
    public async Task AFileWrittenInADirectoryThatThenLeavesIsNotReportedAwayByItself()
    {
        using var tree = new TestTree();
        tree.Write("a/sub/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var directory = await tree.DirectoryInfoAsync("a/sub");
        var file = await tree.FileInfoAsync("a/sub/f.txt");

        tree.Write("a/sub/f.txt", "g");
        Directory.Move(tree.Full("a/sub"), Path.Combine(tree.Container, "outside"));

        var entries = await DrainAsync(watcher, batches);
        Assert.Equal([EventLogChangeType.DeletedOrMovedFrom, EventLogChangeType.Skipped], entries.Select(entry => entry.ChangeType));
        Assert.Equal(directory.Id, entries[0].Id);
        Assert.NotNull(tree.Client.ContentBaselines.Find(file.Id));
    }

    /// <summary>
    /// Two files created in one drain at names that collide by case are both left to the listing, the one read first
    /// included, since neither can be told from the other by name on Proton.
    /// </summary>
    [Fact]
    public async Task TwoFilesCreatedAtNamesThatCollideByCaseAreBothLeftToTheListing()
    {
        using var tree = new TestTree();
        tree.Write("case/other.txt", "o");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Write("case/notes.txt", "n");
        tree.Write("case/NOTES.txt", "N");

        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(await DrainAsync(watcher, batches)).ChangeType);
    }

    /// <summary>
    /// The walk that places the watches hands a directory over before it reads the directory's names, so one created
    /// inside it while its watch is placed is met.
    /// </summary>
    [Fact]
    public void TheWalkReadsADirectorysNamesOnlyAfterHandingItOver()
    {
        using var tree = new TestTree();

        var met = new List<string>();
        foreach (var directory in tree.Client.Directories(string.Empty, tree.RootId))
        {
            met.Add(directory.Name);
            if (met.Count <= 2)
            {
                Directory.CreateDirectory(Path.Combine(tree.RootPath, directory.RelativePath, "late"));
            }
        }

        Assert.Equal([string.Empty, "late", "late"], met);
    }

    /// <summary>
    /// A save names its temporary file after a file, never after a directory, so a file whose name extends the name of a
    /// directory beside it is shown by its directory's first listing.
    /// </summary>
    [Fact]
    public async Task AFileNamedAfterADirectoryBesideItIsListed()
    {
        using var tree = new TestTree();
        tree.Write("d/slice/part.txt", "p");
        tree.Write("d/slice.mjs", "s");
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1) { EngineHoldsName = (_, _) => false };
        watcher.Enable();
        await watcher.GetEventsAsync();

        Assert.Contains(await tree.ListAsync(await tree.DirectoryInfoAsync("d")), child => child.Name == "slice.mjs");
    }

    /// <summary>
    /// A save's temporary file is left out of its directory's first listing though the file it is named after is gone
    /// again by the time the listing judges it, since a name gone since the listing read it still counts as a file's.
    /// </summary>
    [Fact]
    public async Task ASaveNamedFileIsLeftOutThoughItsOriginalIsGoneSinceTheListingReadIt()
    {
        using var tree = new TestTree();
        tree.Write("d/notes.md", "one");
        tree.Write("d/notes.md.tmp.1", "two");
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1) { EngineHoldsName = (_, _) => false };
        watcher.Enable();
        await watcher.GetEventsAsync();
        var directory = await tree.DirectoryInfoAsync("d");

        var judge = tree.Client.MayBeForming!;
        tree.Client.MayBeForming = (directoryId, name, born, isListedFile, identity) =>
        {
            File.Delete(tree.Full("d/notes.md"));
            return judge(directoryId, name, born, isListedFile, identity);
        };

        Assert.DoesNotContain(await tree.ListAsync(directory), child => child.Name == "notes.md.tmp.1");
    }

    /// <summary>
    /// A name a listing leaves out is read at the watcher's next drain, which can read only a directory the watcher holds,
    /// so a listing of any other directory leaves nothing out.
    /// </summary>
    [Fact]
    public async Task AListingOfADirectoryTheWatcherDoesNotHoldLeavesNothingOut()
    {
        using var tree = new TestTree();
        using var watcher = await ReadyAsync(tree);
        watcher.EngineHoldsName = (_, _) => false;

        tree.Write("d/notes.md", "one");
        tree.Write("d/notes.md.bak", "copy");

        var listed = (await tree.ListAsync(await tree.DirectoryInfoAsync("d"))).Select(child => child.Name).ToList();
        Assert.Contains("notes.md", listed);
        Assert.Contains("notes.md.bak", listed);
    }

    /// <summary>A file system mounted inside a watched directory reports nothing and removes nothing.</summary>
    [Fact]
    public async Task MountInsideAWatchedDirectoryReportsNothing()
    {
        using var tree = new TestTree();
        tree.Write("a/sub/known.txt", "k");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        Os.MountTmpfs(tree.Full("a/sub"));
        try
        {
            tree.Write("a/sub/on-mount.txt", "m");
            Assert.Empty(await DrainAsync(watcher, batches));
        }
        finally
        {
            Os.Unmount(tree.Full("a/sub"));
        }

        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.True(File.Exists(tree.Full("a/sub/known.txt")));
    }

    /// <summary>
    /// Across a stop, an edit that keeps size and time while nothing watches is found by its
    /// status change time and a digest comparison, and a rename while nothing watches is not mistaken for an edit.
    /// </summary>
    [Fact]
    public async Task ChangesWhileUnwatchedAreJudgedByTheirDigest()
    {
        using var tree = new TestTree();
        tree.Write("edited.txt", "aaaa");
        PinTime(tree.Full("edited.txt"));
        tree.Write("renamed.txt", "cccc");
        var edited = await UploadedRevisionAsync(tree, "edited.txt");
        var renamed = await UploadedRevisionAsync(tree, "renamed.txt");

        StealthEdit(tree.Full("edited.txt"), "bbbb");
        File.Move(tree.Full("renamed.txt"), tree.Full("moved.txt"));

        Assert.NotEqual(edited, (await tree.FileInfoAsync("edited.txt")).RevisionId);
        Assert.Equal(renamed, (await tree.FileInfoAsync("moved.txt")).RevisionId);
    }

    [Fact]
    public async Task ChangeWhileUnwatchedWithNoRecordedDigestIsTakenAsAnEdit()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        var before = (await tree.FileInfoAsync("f.txt")).RevisionId;

        File.Move(tree.Full("f.txt"), tree.Full("g.txt"));

        Assert.NotEqual(before, (await tree.FileInfoAsync("g.txt")).RevisionId);
    }

    /// <summary>
    /// A same-size write through a memory mapping kept open, with the modification time put back, changes the revision:
    /// the status change time moved, so the content is read, whether or not the watcher saw anything written.
    /// </summary>
    [Fact]
    public async Task WriteThroughAnOpenMappingWithItsTimeRestoredChangesTheRevision()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        PinTime(tree.Full("db.bin"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = (await tree.FileInfoAsync("db.bin")).RevisionId;

        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(tree.Full("db.bin"), FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, 4);
        view.Write(0, (byte)'B');
        view.Flush();
        PinTime(tree.Full("db.bin"));
        await DrainAsync(watcher, batches);
        watcher.RequestRescan();
        await DrainAsync(watcher, batches);
        await ReadAllAsync(tree);

        Assert.Equal("BAAA", await File.ReadAllTextAsync(tree.Full("db.bin"), Cancel));
        Assert.NotEqual(before, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>
    /// A write through a memory mapping raises no event at all, and a whole read of the root finds it, which is why the
    /// service reads every root whole on an interval.
    /// </summary>
    [Fact]
    public async Task WriteThroughAMappingRaisesNoEventAndAWholeReadFindsIt()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        PinTime(tree.Full("db.bin"));
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var before = (await tree.FileInfoAsync("db.bin")).RevisionId;

        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(tree.Full("db.bin"), FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, 4);
        view.Write(1, (byte)'C');
        view.Flush();
        var reported = await DrainAsync(watcher, batches);
        watcher.RequestRescan();
        await DrainAsync(watcher, batches);
        await ReadAllAsync(tree);

        Assert.Empty(reported);
        Assert.NotEqual(before, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>
    /// A thousand files created, read and deleted leave no baseline behind, and the tracker keeps nothing per file
    /// beyond its store, so what it holds follows the live files.
    /// </summary>
    [Fact]
    public async Task ChurnLeavesNothingBehindInTheContentTracker()
    {
        using var tree = new TestTree();
        var store = new InMemoryContentBaselines();
        tree.Client.ContentBaselines = store;
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        for (var cycle = 0; cycle < 1000; cycle++)
        {
            tree.Write($"churn-{cycle}.txt", "x");
            await DrainAsync(watcher, batches);
            File.Delete(tree.Full($"churn-{cycle}.txt"));
            await DrainAsync(watcher, batches);
        }

        Assert.Equal(0, store.Count);
        Assert.All(
            typeof(ContentTracker).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Where(field => field.FieldType != typeof(Action<Native.StatxBuffer>)),
            field => Assert.Equal(typeof(IContentBaselines), field.FieldType));
    }

    /// <summary>A new file whose writer still has it open is not reported until the writer closes it.</summary>
    [Fact]
    public async Task NewFileIsHeldWhileItsWriterHasItOpen()
    {
        using var tree = new TestTree();
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        await using (var writer = new FileStream(tree.Full("large.bin"), FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(new byte[1024], TestContext.Current.CancellationToken);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
            Assert.Empty(await DrainAsync(watcher, batches));
            Assert.Equal(1, watcher.HeldCount);
            await writer.WriteAsync(new byte[1024], TestContext.Current.CancellationToken);
        }

        var entry = Assert.Single(await DrainAsync(watcher, batches));
        Assert.Equal(("large.bin", 2048L), (entry.Name, entry.SizeOnStorage));
        Assert.Equal(0, watcher.HeldCount);
    }

    /// <summary>
    /// An editor's save: a temporary file named after the original is written, closed and renamed over the original.
    /// The temporary file is never reported, and the rename reaches the engine as the original's name now holding a new
    /// object, after the original reported away, which the engine reads as an edit.
    /// </summary>
    [Fact]
    public async Task SavesTemporaryFileIsNeverReportedAndItsRenameReplacesTheOriginal()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);
        var original = (await tree.FileInfoAsync("notes.md")).Id;

        tree.Write("notes.md.tmp.4242.0123456789ab", "two");
        Assert.Empty(await DrainAsync(watcher, batches));
        File.Move(tree.Full("notes.md.tmp.4242.0123456789ab"), tree.Full("notes.md"), overwrite: true);
        var entries = await DrainAsync(watcher, batches);

        Assert.DoesNotContain(entries, entry => entry.Name?.Contains(".tmp.", StringComparison.Ordinal) == true);
        Assert.Equal(2, entries.Count);
        Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, original), (entries[0].ChangeType, entries[0].Id));
        Assert.Equal((EventLogChangeType.ChangedOrMoved, "notes.md", (await tree.FileInfoAsync("notes.md")).Id), (entries[1].ChangeType, entries[1].Name, entries[1].Id));
        Assert.Equal(0, watcher.HeldCount);
    }

    /// <summary>
    /// A listing of the directory while a save's temporary file is held leaves that file out, as the watcher's reports
    /// do, and shows it again once the hold ends.
    /// </summary>
    [Fact]
    public async Task AListingLeavesOutAFileTheWatcherHolds()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        tree.Write("notes.md.emit.4069335", "two");
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.Equal(1, watcher.HeldCount);
        Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.emit.4069335");

        clock.Now += InotifyEventLog.Quiet;
        Assert.Equal("notes.md.emit.4069335", Assert.Single(await DrainAsync(watcher, batches)).Name);
        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.emit.4069335");
    }

    /// <summary>
    /// A new file its writer keeps open past the quiet is still held, and a listing leaves it out by the watcher's hold
    /// alone, whatever its name and however long ago it was born; once the writer closes it, it is reported and listed.
    /// </summary>
    [Fact]
    public async Task AListingLeavesOutAFileHeldOpenPastTheQuiet()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        await using (var writer = new FileStream(tree.Full("large.bin"), FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(new byte[1024], TestContext.Current.CancellationToken);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
            Assert.Empty(await DrainAsync(watcher, batches));
            await Task.Delay(InotifyEventLog.Quiet + TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            Assert.Empty(await DrainAsync(watcher, batches));
            Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "large.bin");
        }

        Assert.Equal("large.bin", Assert.Single(await DrainAsync(watcher, batches)).Name);
        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "large.bin");
    }

    /// <summary>
    /// A listing can meet a save's temporary file before the watcher has read a single event for it: within the
    /// millisecond a save takes, or for as long as a whole read keeps the engine from asking for events. The listing
    /// leaves out a file it finds new to the watcher and named as a save's temporary file, however long ago it was born;
    /// a new file of any other name is listed at once. Once the watcher reads the file's events and its quiet passes, it
    /// is reported and listed.
    /// </summary>
    [Fact]
    public async Task AListingLeavesOutASaveTemporaryTheWatcherHasNotReadWhateverItsAge()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        tree.Write("notes.md.idx.1305", "two");
        tree.Write("other.txt", "new");
        var listed = (await tree.ListAsync(tree.RootNode)).Select(child => child.Name).ToList();
        Assert.DoesNotContain("notes.md.idx.1305", listed);
        Assert.Contains("other.txt", listed);

        await Task.Delay(InotifyEventLog.Quiet + TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.idx.1305");

        await DrainAsync(watcher, batches);
        await Task.Delay(InotifyEventLog.Quiet + TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        Assert.Contains("notes.md.idx.1305", (await DrainAsync(watcher, batches)).Select(entry => entry.Name));
        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.idx.1305");
    }

    /// <summary>
    /// A file held in a directory whose children the watcher has not yet seen listed in full stays in every listing,
    /// because there a name the watcher does not know may still be one the engine knows, and leaving it out would read
    /// to the engine as its deletion.
    /// </summary>
    [Fact]
    public async Task AFileHeldBeforeItsDirectoryWasListedStaysInListings()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        var batches = Collect(watcher);

        await using (var writer = new FileStream(tree.Full("notes.md"), FileMode.Append, FileAccess.Write))
        {
            await writer.WriteAsync(new byte[16], TestContext.Current.CancellationToken);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
            await DrainAsync(watcher, batches);
            Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md");
        }
    }

    /// <summary>A closed new file whose name extends a sibling's and stays where it is is reported once it has been quiet.</summary>
    [Fact]
    public async Task ClosedFileNamedAfterASiblingIsReportedOnceQuiet()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        tree.Write("notes.md.bak", "copy");
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.False(watcher.HasPendingChanges);

        clock.Now += InotifyEventLog.Quiet;
        Assert.True(watcher.HasPendingChanges);
        Assert.Equal("notes.md.bak", Assert.Single(await DrainAsync(watcher, batches)).Name);
    }

    /// <summary>A new file its writer keeps open is reported once it has been held for the longest hold, so it still synchronises.</summary>
    [Fact]
    public async Task FileKeptOpenIsReportedAtTheLongestHold()
    {
        using var tree = new TestTree();
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        await using var writer = new FileStream(tree.Full("growing.log"), FileMode.CreateNew, FileAccess.Write);
        await writer.WriteAsync(new byte[16], TestContext.Current.CancellationToken);
        await writer.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await DrainAsync(watcher, batches));
        clock.Now += InotifyEventLog.Quiet;
        Assert.False(watcher.HasPendingChanges);

        clock.Now += InotifyEventLog.LongestHold;
        Assert.True(watcher.HasPendingChanges);
        Assert.Equal("growing.log", Assert.Single(await DrainAsync(watcher, batches)).Name);
    }

    /// <summary>
    /// A save's temporary file the watcher holds while its writer keeps it open is still held, and still left out of the
    /// folder's first listing, after the watches are placed again, as at a remount or a lost queue.
    /// </summary>
    [Fact]
    public async Task AHoldSurvivesTheWatchesBeingPlacedAgain()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        await using var writer = new FileStream(tree.Full("notes.md.emit.4069335"), FileMode.CreateNew, FileAccess.Write);
        await writer.WriteAsync(new byte[16], TestContext.Current.CancellationToken);
        await writer.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.emit.4069335");

        watcher.RequestRebuild();
        await DrainAsync(watcher, batches);
        Assert.Equal(1, watcher.HeldCount);
        Assert.Equal(["notes.md"], (await tree.ListAsync(tree.RootNode)).Select(child => child.Name));
    }

    /// <summary>
    /// The engine's own store decides a folder's first listing: a name it holds is never left out, however new the file
    /// looks, and a save's temporary file it holds nothing of is left out, however old the file is.
    /// </summary>
    [Fact]
    public async Task TheEnginesStoreDecidesAFoldersFirstListing()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        tree.Write("notes.md.old.1", "an old temporary the engine never knew");
        tree.Write("report.md", "two");
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1)
        {
            EngineHoldsName = (_, name) => name is "notes.md" or "report.md" or "report.md.bak",
        };
        watcher.Enable();
        await watcher.GetEventsAsync();
        var batches = Collect(watcher);

        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        tree.Write("report.md.bak", "a copy the engine holds, born after the watches");
        await DrainAsync(watcher, batches);

        var listed = (await tree.ListAsync(tree.RootNode)).Select(child => child.Name).ToList();
        Assert.Contains("report.md.bak", listed);
        Assert.DoesNotContain("notes.md.old.1", listed);
        Assert.Contains("notes.md", listed);
    }

    /// <summary>
    /// The engine's store is asked about a folder's first listing by that folder's own identity: a save's temporary file
    /// the store holds in a subfolder is shown there, and one it holds nothing of is left out, so no other folder's
    /// answer stands in for the subfolder's.
    /// </summary>
    [Fact]
    public async Task TheStoreIsAskedByTheFoldersOwnIdentity()
    {
        using var tree = new TestTree();
        tree.Write("d/notes.md", "one");
        tree.Write("d/notes.md.bak", "a copy the engine holds in this folder");
        tree.Write("d/notes.md.old.1", "an old temporary the engine never knew");
        var folder = await tree.DirectoryInfoAsync("d");
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1)
        {
            EngineHoldsName = (directoryId, name) => directoryId == folder.Id && name is "notes.md" or "notes.md.bak",
        };
        watcher.Enable();
        await watcher.GetEventsAsync();

        var listed = (await tree.ListAsync(folder)).Select(child => child.Name).ToList();
        Assert.Contains("notes.md.bak", listed);
        Assert.DoesNotContain("notes.md.old.1", listed);
        Assert.Contains("notes.md", listed);
    }

    /// <summary>
    /// A file the engine renames to a name extending a sibling's is one the engine knows, so a listing made before the
    /// watcher reads the rename shows it rather than leaving it out as a save's temporary file.
    /// </summary>
    [Fact]
    public async Task AFileTheEngineRenamedIsListedBeforeTheWatcherReadsTheRename()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        tree.Write("old.txt", "two");
        using var watcher = await ReadyAsync(tree);

        await tree.Client.MoveAsync(await tree.FileInfoAsync("old.txt"), NodeInfo<long>.File().WithName("notes.md.bak"), TestTree.Cancel);

        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.bak");
    }

    /// <summary>
    /// A file named as a save's temporary file, written into a new directory before its watch was placed, raised no event
    /// of its own: the directory's first listing leaves it out, and the watcher reads it at its next drain, holds it for the
    /// quiet and reports it, so it is never left out of listings for good.
    /// </summary>
    [Fact]
    public async Task ASaveNamedFileAListingLeftOutIsReadByTheWatcher()
    {
        using var tree = new TestTree();
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        // File systems stamp a file's birth from the kernel's coarse clock, which can trail the moment the watches were
        // placed by a tick, so the files are born well after it.
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Directory.CreateDirectory(tree.Full("d"));
        tree.Write("d/notes.md", "one");
        tree.Write("d/notes.md.bak", "copy");
        Assert.True(Assert.Single(await DrainAsync(watcher, batches)).Attributes.HasFlag(FileAttributes.Directory));

        var directory = await tree.DirectoryInfoAsync("d");
        Assert.Equal(["notes.md"], (await tree.ListAsync(directory)).Select(child => child.Name));
        Assert.True(watcher.HasPendingChanges);
        Assert.Empty(await DrainAsync(watcher, batches));

        clock.Now += InotifyEventLog.Quiet;
        Assert.Equal("notes.md.bak", Assert.Single(await DrainAsync(watcher, batches)).Name);
        Assert.Contains(await tree.ListAsync(directory), child => child.Name == "notes.md.bak");
    }

    /// <summary>
    /// A save's temporary file its writer keeps open is held past the minute any other new file is held for, and left out
    /// of listings meanwhile, so a slow save still reaches the engine as a rename over its original; it is reported at the
    /// longest save hold.
    /// </summary>
    [Fact]
    public async Task SaveTemporaryKeptOpenIsHeldUntilTheLongestSaveHold()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        await using var writer = new FileStream(tree.Full("notes.md.tmp.4242"), FileMode.CreateNew, FileAccess.Write);
        await writer.WriteAsync(new byte[16], TestContext.Current.CancellationToken);
        await writer.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await DrainAsync(watcher, batches));

        clock.Now += InotifyEventLog.LongestHold;
        Assert.False(watcher.HasPendingChanges);
        Assert.Empty(await DrainAsync(watcher, batches));
        Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.tmp.4242");

        clock.Now += InotifyEventLog.LongestSaveHold - InotifyEventLog.LongestHold;
        Assert.True(watcher.HasPendingChanges);
        Assert.Equal("notes.md.tmp.4242", Assert.Single(await DrainAsync(watcher, batches)).Name);
    }

    /// <summary>
    /// A change waiting in the watcher's queue is stamped at the first check that finds the queue readable, without the
    /// queue being read, and keeps that stamp however often it is checked again; the drain that reads the queue clears it,
    /// and a check with nothing waiting stamps nothing.
    /// </summary>
    [Fact]
    public async Task AChangeWaitingInTheQueueKeepsItsFirstStampUntilADrainReadsIt()
    {
        using var tree = new TestTree();
        var clock = new ManualClock();
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1, time: clock);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await ReadAllAsync(tree);
        var batches = Collect(watcher);

        watcher.NoteWaiting();
        Assert.Null(watcher.WaitingSince);

        tree.Write("saved.md", "first");
        var first = clock.Now;
        watcher.NoteWaiting();
        clock.Now += TimeSpan.FromHours(3);
        watcher.NoteWaiting();
        Assert.Equal(first, watcher.WaitingSince);

        Assert.Equal("saved.md", Assert.Single(await DrainAsync(watcher, batches)).Name);
        Assert.Null(watcher.WaitingSince);
        watcher.NoteWaiting();
        Assert.Null(watcher.WaitingSince);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static InotifyEventLog Started(TestTree tree, out List<IReadOnlyCollection<EventLogEntry<long>>> batches)
    {
        var received = new List<IReadOnlyCollection<EventLogEntry<long>>>();
        var watcher = new InotifyEventLog(tree.Client, volumeId: 1);
        watcher.LogEntriesReceived += (_, batch) => received.Add(batch.Entries);
        watcher.Enable();
        watcher.GetEventsAsync().GetAwaiter().GetResult();
        batches = received;
        return watcher;
    }

    /// <summary>A started watcher after the full re-read it asks for, as the engine would perform it.</summary>
    private static async Task<InotifyEventLog> ReadyAsync(TestTree tree)
    {
        var watcher = Started(tree, out _);
        await ReadAllAsync(tree);
        return watcher;
    }

    /// <summary>
    /// Creates a directory inside another in the drain that meets a name no entry can carry, made by
    /// <paramref name="obstruct"/> in the folder <c>a</c>, and requires both to be watched and to report from then on.
    /// </summary>
    private static async Task ADirectoryCreatedInTheSameDrainIsWatchedAsync(Action<TestTree> obstruct)
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await ReadyAsync(tree);
        var batches = Collect(watcher);

        obstruct(tree);
        Directory.CreateDirectory(tree.Full("new/inner"));

        Assert.Collection(
            await DrainAsync(watcher, batches),
            created => Assert.Equal((EventLogChangeType.ChangedOrMoved, "new"), (created.ChangeType, created.Path)),
            reread => Assert.Equal(EventLogChangeType.Skipped, reread.ChangeType));
        Assert.Equal(4, watcher.WatchCount);
        await ReadAllAsync(tree);

        tree.Write("new/inner/x.txt", "x");
        Assert.Equal("new/inner/x.txt", Assert.Single(await DrainAsync(watcher, batches)).Path);
    }

    private static List<IReadOnlyCollection<EventLogEntry<long>>> Collect(InotifyEventLog watcher)
    {
        var batches = new List<IReadOnlyCollection<EventLogEntry<long>>>();
        watcher.LogEntriesReceived += (_, batch) => batches.Add(batch.Entries);
        return batches;
    }

    private static async Task<List<EventLogEntry<long>>> DrainAsync(InotifyEventLog watcher, List<IReadOnlyCollection<EventLogEntry<long>>> batches)
    {
        batches.Clear();
        await watcher.GetEventsAsync();
        return batches.SelectMany(batch => batch).ToList();
    }

    private static async Task ReadAllAsync(TestTree tree)
    {
        var pending = new Stack<NodeInfo<long>>([tree.RootNode]);
        while (pending.TryPop(out var directory))
        {
            try
            {
                foreach (var child in await tree.ListAsync(directory))
                {
                    if (child.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        pending.Push(child);
                    }
                }
            }
            catch (FileSystemClientException<long>)
            {
                // A held directory, which the engine also leaves as it was.
            }
        }
    }

    /// <summary>
    /// Sets a whole-second modification time, which the runtime can restore exactly, so a test's revision change can only
    /// come from the content stamp.
    /// </summary>
    private static void PinTime(string path) => File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    /// <summary>Rewrites a file with content of the same length and puts its modification time back.</summary>
    private static void StealthEdit(string path, string content)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified);
    }

    /// <summary>The revision a file has after the engine read its digest for an upload, as an upload records it.</summary>
    private static async Task<string?> UploadedRevisionAsync(TestTree tree, string relativePath)
    {
        var info = await tree.FileInfoAsync(relativePath);
        using var source = await tree.Client.OpenFileForReadingAsync(info, Cancel);
        await source.GetContentChecksumAsync(Cancel);
        return (await tree.FileInfoAsync(relativePath)).RevisionId;
    }
}

/// <summary>
/// The serialised collection for tests that change a limit of the whole process, or that start another program: until it
/// becomes that program, the child holds every descriptor this process has open, which a lease or an unmount in a test
/// beside it would meet as a file in use.
/// </summary>
[CollectionDefinition(nameof(ProcessLimits), DisableParallelization = true)]
public sealed class ProcessLimits;

/// <summary>
/// The watcher under the process's descriptor limit: placing its watches holds a descriptor for each level of the tree it
/// has descended, never one for each directory it has found, so a folder of more directories than the process may hold
/// descriptors is still watched whole, every directory with its own watch; and a walk that runs out all the same reports
/// the root unwatchable rather than watched in part.
/// </summary>
[Collection(nameof(ProcessLimits))]
public sealed class WatcherDescriptorTests
{
    [Fact]
    public void AFolderOfMoreDirectoriesThanTheDescriptorLimitIsWatchedWhole()
    {
        using var tree = new TestTree();
        for (var index = 0; index < 1500; index++)
        {
            Directory.CreateDirectory(tree.Full($"wide/d{index:0000}"));
        }

        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1);
        string? degraded;
        using (Os.LowerDescriptorLimit((ulong)Directory.GetFiles("/proc/self/fd").Length + 256))
        {
            watcher.Enable();
            degraded = watcher.EnsureWatched();
        }

        Assert.Null(degraded);
        Assert.Equal(1502, watcher.WatchCount);
    }

    /// <summary>
    /// A walk that runs out of descriptors partway down, here a chain two hundred folders deep under a limit a few descriptors
    /// above what the process holds, leaves the root unwatchable with the failure, rather than taking the folders it never
    /// reached for gone and reporting the root watched.
    /// </summary>
    [Fact]
    public void AWalkThatRunsOutOfDescriptorsLeavesTheRootUnwatchable()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full(string.Join('/', Enumerable.Range(0, 200).Select(level => $"l{level:000}"))));

        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1);
        string? degraded;
        using (Os.LowerDescriptorLimit((ulong)Directory.GetFiles("/proc/self/fd").Length + 6))
        {
            watcher.Enable();
            degraded = watcher.EnsureWatched();
        }

        Assert.NotNull(degraded);
        Assert.Equal(0, watcher.WatchCount);
    }
}
