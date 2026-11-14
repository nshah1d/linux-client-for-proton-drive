using DriveLinux.Service.Remote;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The folders a root holds as recently read live: a change in a deep folder reads the folders above it once rather than
/// once per change, and a folder that left the root on the web is refused as soon as the feed reports it, or at the
/// latest once what was read of it has expired.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private const int ChainDepth = 30;

    [Fact]
    public async Task FilesCreatedInADeepFolderReadItsAncestryOnce()
    {
        var (drive, deepest) = Chain();
        var client = new RemoteFileSystemClient(drive, RootInfo, placements: new FolderPlacements(new ManualClock()));

        for (var index = 0; index < 20; index++)
        {
            await using var destination = await client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName($"f{index:D2}.bin").WithSize(1), null, null!, null!, null, Cancel);
        }

        // Every folder from the deepest to the root, each read once.
        Assert.Equal(ChainDepth + 1, drive.Reads);
    }

    [Fact]
    public async Task AFolderTrashedOnTheWebIsRefusedOnceTheFeedReportsIt()
    {
        var (drive, deepest) = Chain();
        var placements = new FolderPlacements(new ManualClock());
        var client = new RemoteFileSystemClient(drive, RootInfo, placements: placements);
        var (log, _, _) = EventLog(drive, cursor: "e0", placements);
        await using (await client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName("before.bin").WithSize(1), null, null!, null!, null, Cancel))
        {
        }

        var middle = Level(ChainDepth / 2);
        await drive.TrashAsync(middle, Cancel);
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, middle, Level(ChainDepth / 2 - 1), IsTrashed: true));
        await log.GetEventsAsync();

        var refused = await Fails(() => client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName("after.bin").WithSize(1), null, null!, null!, null, Cancel));
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
    }

    /// <summary>
    /// A request that changes an existing object rests on its placement as Proton holds it now: with a folder above it
    /// moved out of the root and its reading still held, the removal, the move and the new revision are each refused and
    /// nothing changes on Proton.
    /// </summary>
    [Fact]
    public async Task AChangeToAnObjectWhoseFolderMovedOutUnreportedIsRefusedWhileItsReadingIsHeld()
    {
        var (drive, deepest) = Chain();
        drive.Add(File("vol~kept", deepest, "kept.bin", "vol~kept~r1", 1));
        var client = new RemoteFileSystemClient(drive, RootInfo, placements: new FolderPlacements(new ManualClock()));
        await using (await client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName("before.bin").WithSize(1), null, null!, null!, null, Cancel))
        {
        }

        var middle = Level(ChainDepth / 2);
        drive.Remove(middle);
        drive.Add(Folder(middle, "vol~elsewhere", Level(ChainDepth / 2)));
        var changes = drive.Changes.Count;
        var kept = NodeInfo<string>.File().WithId("vol~kept").WithParentId(deepest).WithName("kept.bin").WithRevisionId("vol~kept~r1").WithSize(1);

        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.DeleteAsync(kept, Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.MoveAsync(kept, NodeInfo<string>.File().WithParentId(deepest).WithName("moved.bin"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.CreateRevisionAsync(kept, 2, DateTime.UtcNow, null, null!, null!, null, Cancel))).ErrorCode);
        Assert.Equal(changes, drive.Changes.Count);
    }

    /// <summary>
    /// A change to an existing object whose folders a batched read leaves out is not refused: each omitted folder is read
    /// alone, and where it still stands in its place the change is made.
    /// </summary>
    [Fact]
    public async Task AChangeWhoseAncestryABatchLeavesOutIsMadeOnceEachFolderIsReadAlone()
    {
        var (drive, deepest) = Chain();
        drive.Add(File("vol~kept", deepest, "kept.bin", "vol~kept~r1", 1));
        var client = new RemoteFileSystemClient(drive, RootInfo, placements: new FolderPlacements(new ManualClock()));
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { Level(ChainDepth / 2) };
        var kept = NodeInfo<string>.File().WithId("vol~kept").WithParentId(deepest).WithName("kept.bin").WithRevisionId("vol~kept~r1").WithSize(1);

        await client.DeleteAsync(kept, Cancel);

        Assert.True((await drive.GetAsync("vol~kept", Cancel))!.IsTrashed);
    }

    [Fact]
    public async Task AFolderMovedOutOfTheRootUnreportedIsRefusedOnceItsReadingExpires()
    {
        var (drive, deepest) = Chain();
        var clock = new ManualClock();
        var client = new RemoteFileSystemClient(drive, RootInfo, placements: new FolderPlacements(clock));
        await using (await client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName("before.bin").WithSize(1), null, null!, null!, null, Cancel))
        {
        }

        var middle = Level(ChainDepth / 2);
        drive.Remove(middle);
        drive.Add(Folder(middle, "vol~elsewhere", Level(ChainDepth / 2)));
        clock.Advance(FolderPlacements.Lifetime);

        var refused = await Fails(() => client.CreateFileAsync(NodeInfo<string>.File().WithParentId(deepest).WithName("after.bin").WithSize(1), null, null!, null!, null, Cancel));
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
    }

    [Fact]
    public async Task ChangesInADeepFolderAcrossReadingsPlaceItsAncestryOnce()
    {
        var (drive, deepest) = Chain();
        var (log, store, batches) = EventLog(drive, cursor: "e0", new FolderPlacements(new ManualClock()));
        var reads = drive.Reads;
        for (var index = 1; index <= 10; index++)
        {
            drive.Add(File($"vol~f{index}", deepest, $"f{index}.bin", $"vol~f{index}~r1", 1));
            drive.Feed.Add(new DriveChange($"e{index}", DriveChangeKind.NodeUpdated, $"vol~f{index}", deepest));
            await log.GetEventsAsync();
            batches[^1].ConsiderEventsProcessed();
        }

        Assert.All(batches, batch => Assert.Equal(EventLogChangeType.ChangedOrMoved, Assert.Single(batch.Entries).ChangeType));
        Assert.Equal(string.Join('/', Enumerable.Range(1, ChainDepth).Select(level => $"l{level:D2}")) + "/f10.bin", batches[^1].Entries.Single().Path);
        Assert.Equal("e10", store.Get<string>(RemoteEventLog.CursorKey));

        // Each reading reads its changed node in one batch; the deepest folder and every folder above it but the root once.
        Assert.Equal(10 + ChainDepth, drive.Reads - reads);
    }

    [Fact]
    public void FoldersHeldStayWithinTwiceThoseReadInOneLifetime()
    {
        var clock = new ManualClock();
        var placements = new FolderPlacements(clock);
        for (var index = 0; index < 50_000; index++)
        {
            placements.Remember(Folder($"vol~x{index}", Root, $"x{index}"), $"vol~x{index}");
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        // A lifetime of sixty seconds at one folder every ten milliseconds is 6,000 folders.
        Assert.InRange(placements.Count, 1, 12_000);
    }

    /// <summary>A Drive holding the root and a chain of folders <see cref="ChainDepth"/> deep beneath it.</summary>
    private static (FakeDrive Drive, string Deepest) Chain()
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"));
        var parent = Root;
        for (var level = 1; level <= ChainDepth; level++)
        {
            drive.Add(Folder(Level(level), parent, $"l{level:D2}"));
            parent = Level(level);
        }

        return (drive, parent);
    }

    private static string Level(int level) => $"vol~l{level:D2}";

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
