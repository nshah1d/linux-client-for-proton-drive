using DriveLinux.Local;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.LinkSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Files with several names through the production engine: each name synchronises as a file of its own, a link made or
/// removed sends nothing but the name it adds or takes away, a change through one name reaches every other, and a folder
/// holding links holds back nothing elsewhere in the root.
/// </summary>
public sealed class HardLinkTests
{
    /// <summary>Every name of a file reaches the remote whole, and neither a whole read nor a restart then sends anything.</summary>
    [Fact]
    public async Task EveryNameReachesTheRemoteAndIsSentOnce()
    {
        await using var world = new World();
        world.WriteLocal("store/one", Content("one", 1));
        world.WriteLocal("store/two", Content("two", 1));
        world.WriteLocal("plain.txt", Content("plain", 1));
        Link(world, "store/one", "subject/a/one.txt");
        Link(world, "store/one", "subject/b/one.txt");
        Link(world, "store/two", "subject/a/two.txt");
        await world.StartHostAsync();
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Empty(world.Coverage.Gaps);
        Assert.Equal(6, world.RemoteEffects().Count(effect => effect.Operation == "create-file"));

        await ReadWholeAsync(world);
        await world.RestartHostAsync();
        await world.SyncAsync();
        Assert.Empty(world.RemoteEffects());
    }

    /// <summary>
    /// Links made to synchronised files, while watched and while stopped, send the new names alone. The names already there
    /// keep their nodes and their content is not sent again, though each now has another identity.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkToASynchronisedFileSendsTheNewNameAlone(bool watched)
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        await world.SyncAsync();
        var node = world.RemoteNode("a.txt")!.Id;
        world.RemoteEffects();

        await ChangeAsync(world, watched, () => Link(world, "a.txt", "d/b.txt"));

        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("a.txt")!.Id);
        Assert.Equal(["d", "d/b.txt"], world.RemoteEffects().Select(effect => effect.Path));
        await ReadWholeAsync(world);
        Assert.Empty(world.RemoteEffects());
    }

    /// <summary>A name removed is the only thing trashed, whichever name of the file it was, and the name left keeps its node.</summary>
    [Theory]
    [InlineData(true, "a.txt", "b.txt")]
    [InlineData(true, "b.txt", "a.txt")]
    [InlineData(false, "a.txt", "b.txt")]
    public async Task ANameRemovedTakesNothingElseWithIt(bool watched, string removed, string left)
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        await world.SyncAsync();
        Link(world, "a.txt", "b.txt");
        await world.SyncAsync();
        await ReadWholeAsync(world);
        var node = world.RemoteNode(left)!.Id;
        world.RemoteEffects();

        await ChangeAsync(world, watched, () => File.Delete(world.Full(removed)));

        world.AssertConverged();
        await ReadWholeAsync(world);
        Assert.Equal(node, world.RemoteNode(left)!.Id);
        Assert.Equal(("trash", $"{removed} (1 objects)"), Assert.Single(world.RemoteEffects()));
    }

    /// <summary>
    /// An edit through one name reaches that name at once and every other at the next whole read, one that keeps the size
    /// and modification time included, each as one new revision of the node it had.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditThroughOneNameReachesTheOthers(bool keepsSizeAndTime)
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/a.txt", Content("a", 1));
        Link(world, "d/a.txt", "e/b.txt");
        await world.SyncAsync();
        var node = world.RemoteNode("e/b.txt")!.Id;
        world.RemoteEffects();

        var modified = File.GetLastWriteTimeUtc(world.Full("d/a.txt"));
        File.WriteAllBytes(world.Full("d/a.txt"), Content("a", 2));
        if (keepsSizeAndTime)
        {
            File.SetLastWriteTimeUtc(world.Full("d/a.txt"), modified);
        }

        await world.SyncAsync();
        Assert.Equal(Content("a", 2), world.RemoteNode("d/a.txt")!.Content);
        await ReadWholeAsync(world);

        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("e/b.txt")!.Id);
        Assert.Equal(
            [("write-revision", "d/a.txt"), ("write-revision", "e/b.txt")],
            world.RemoteEffects().Order());
    }

    /// <summary>
    /// A new version from the web takes the place of the name it was made at and leaves the other name with the content it
    /// had, on the disk and on the remote.
    /// </summary>
    [Fact]
    public async Task AWebEditChangesTheNameItWasMadeAtAndNoOther()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        Link(world, "a.txt", "b.txt");
        await world.SyncAsync();
        world.RemoteEffects();

        world.RemoteTree.Write(world.RemoteNode("a.txt")!, Content("web", 1));
        world.RemoteEvents.Push(world.Remote.EntryFor(world.RemoteNode("a.txt")!, EventLogChangeType.Changed));
        await world.SyncAsync();
        await ReadWholeAsync(world);

        Assert.Equal(Content("web", 1), File.ReadAllBytes(world.Full("a.txt")));
        Assert.Equal(Content("a", 1), File.ReadAllBytes(world.Full("b.txt")));
        world.AssertConverged();
        Assert.Empty(world.RemoteEffects());
        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(world.RootPath).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>A name renamed on the web is renamed on the disk, keeps its node, and nothing is sent.</summary>
    [Fact]
    public async Task ANameRenamedOnTheWebKeepsItsNode()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        Link(world, "a.txt", "b.txt");
        await world.SyncAsync();
        var renamed = world.RemoteNode("b.txt")!;
        world.RemoteEffects();

        world.RemoteTree.Move(renamed, world.RemoteTree.Root, "c.txt");
        world.RemoteEvents.Push(world.Remote.EntryFor(renamed, EventLogChangeType.ChangedOrMoved));
        await world.SyncAsync();
        await ReadWholeAsync(world);

        world.AssertConverged();
        Assert.Equal(renamed.Id, world.RemoteNode("c.txt")!.Id);
        Assert.Empty(world.RemoteEffects());
    }

    /// <summary>A folder moved on the disk with linked files in it is moved on the remote, and every file keeps its node.</summary>
    [Fact]
    public async Task AFolderMovedWithItsLinkedFilesKeepsTheirNodes()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/a.txt", Content("a", 1));
        Link(world, "d/a.txt", "d/b.txt");
        Link(world, "d/a.txt", "c.txt");
        await world.SyncAsync();
        var (first, second) = (world.RemoteNode("d/a.txt")!.Id, world.RemoteNode("d/b.txt")!.Id);
        world.RemoteEffects();

        Directory.Move(world.Full("d"), world.Full("e"));
        await world.SyncAsync();
        await ReadWholeAsync(world);

        world.AssertConverged();
        Assert.Equal((first, second), (world.RemoteNode("e/a.txt")!.Id, world.RemoteNode("e/b.txt")!.Id));
        Assert.Equal(("move", "e"), Assert.Single(world.RemoteEffects()));
    }

    /// <summary>
    /// A program that publishes a file by linking its temporary one into place and removing the temporary name leaves one
    /// file on the remote, whether a pass reads between the two or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFilePublishedThroughALinkEndsAsOneFile(bool readBetween)
    {
        await using var world = await StartedAsync();
        world.WriteLocal("kept.txt", Content("kept", 1));
        await world.SyncAsync();

        world.WriteLocal("events/staged-4242", Content("event", 1));
        if (readBetween)
        {
            await world.SyncAsync();
        }

        Link(world, "events/staged-4242", "events/event.md");
        if (readBetween)
        {
            await world.SyncAsync();
        }

        File.Delete(world.Full("events/staged-4242"));
        await world.SyncAsync();
        await ReadWholeAsync(world);

        world.AssertConverged();
        Assert.Equal(["event.md"], world.RemoteNode("events")!.Children.Select(child => child.Name));
    }

    /// <summary>
    /// While a folder holds linked files, and a whole read has listed it, a file deleted elsewhere in the root is deleted on
    /// the remote, and a replaced one stays one file there: no folder is left unread for the links, so the engine holds
    /// nothing back.
    /// </summary>
    [Fact]
    public async Task AFolderOfLinksHoldsBackNothingElsewhere()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("links/a.txt", Content("a", 1));
        world.WriteLocal("elsewhere/gone.txt", Content("gone", 1));
        world.WriteLocal("elsewhere/replaced.txt", Content("replaced", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        Link(world, "links/a.txt", "links/b.txt");
        await ReadWholeAsync(world);
        File.Delete(world.Full("elsewhere/gone.txt"));
        File.Delete(world.Full("elsewhere/replaced.txt"));
        world.WriteLocal("elsewhere/replaced.txt", Content("replaced", 2));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(
            [("create-file", "links/b.txt"), ("trash", "elsewhere/gone.txt (1 objects)"), ("write-revision", "elsewhere/replaced.txt")],
            world.RemoteEffects().Order());
    }

    /// <summary>Makes a change while the engine runs, or while it is stopped so that only the next start's whole read can find it.</summary>
    private static async Task ChangeAsync(World world, bool watched, Action change)
    {
        if (!watched)
        {
            await world.StopHostAsync();
        }

        change();
        if (!watched)
        {
            await world.StartHostAsync();
        }

        await world.SyncAsync();
    }
}

/// <summary>What the tests of linked files do to a world beyond changing its files.</summary>
internal static class LinkSteps
{
    /// <summary>Gives a file a second name, making the folder it goes in.</summary>
    public static void Link(World world, string existing, string added)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(world.Full(added))!);
        Os.HardLink(world.Full(existing), world.Full(added));
    }

    /// <summary>Reads the whole root again, as the periodic check does, and lets the engine settle.</summary>
    public static async Task ReadWholeAsync(World world, int maxPasses = 40)
    {
        world.LocalEvents.RequestRescan();
        await world.SyncAsync(maxPasses);
    }
}

/// <summary>Linked files under every kind of change at once.</summary>
public sealed class HardLinkChurnTests
{
    /// <summary>How many changes one run makes, unless DRIVE_LINUX_CHURN names another number.</summary>
    private const int Steps = 120;

    /// <summary>
    /// How many passes, a second apart, the engine may take to settle. It waits longer before each further attempt on a
    /// file that keeps failing, more than nine minutes before the sixth, and many changes to few names make several fail.
    /// </summary>
    private const int SettlingPasses = 700;

    private static readonly string[] ChurnedFolders = ["a", "b", "c"];

    private static readonly string[] ChurnedFiles = ["x", "y", "z"];

    /// <summary>
    /// Links, removals, renames, edits, edits that keep the time, and web changes, drawn from a fixed seed over a few names
    /// and with the engine run between them at random, end with both sides holding the same files and nothing left to send.
    /// DRIVE_LINUX_CHURN_SEED adds to every seed, for a longer search than the ordinary build makes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ChurnOverLinkedNamesConverges(int seed)
    {
        var steps = int.TryParse(Environment.GetEnvironmentVariable("DRIVE_LINUX_CHURN"), out var asked) ? asked : Steps;
        seed += int.TryParse(Environment.GetEnvironmentVariable("DRIVE_LINUX_CHURN_SEED"), out var added) ? added : 0;
        await using var world = await StartedAsync();
        var random = new Random(seed);
        string[] names = [.. from folder in ChurnedFolders from file in ChurnedFiles select $"{folder}/{file}"];
        foreach (var folder in ChurnedFolders)
        {
            Directory.CreateDirectory(world.Full(folder));
        }

        await world.SyncAsync();
        for (var step = 0; step < steps; step++)
        {
            var (from, to) = (names[random.Next(names.Length)], names[random.Next(names.Length)]);
            var (source, target) = (world.Full(from), world.Full(to));
            switch (random.Next(9))
            {
                case 0 or 1 when File.Exists(source) && !File.Exists(target):
                    Os.HardLink(source, target);
                    break;
                case 2:
                    File.Delete(source);
                    break;
                case 3 when File.Exists(source) && from != to:
                    File.Move(source, target, overwrite: true);
                    break;
                case 4 or 5:
                    File.WriteAllBytes(source, Content(from, step, 64));
                    break;
                case 6:
                    var modified = File.Exists(source) ? File.GetLastWriteTimeUtc(source) : DateTime.UtcNow;
                    File.WriteAllBytes(source, Content(from, step, 64));
                    File.SetLastWriteTimeUtc(source, modified);
                    break;
                case 7 when world.RemoteNode(from) is { } node:
                    world.RemoteTree.Write(node, Content($"web {from}", step, 64));
                    world.RemoteEvents.Push(world.Remote.EntryFor(node, EventLogChangeType.Changed));
                    break;
                default:
                    if (random.Next(3) == 0)
                    {
                        await world.Host!.RunUntilQuiescentAsync(maxPasses: random.Next(1, 4), Cancel);
                    }

                    break;
            }
        }

        await world.SyncAsync(SettlingPasses);
        await ReadWholeAsync(world, SettlingPasses);
        await ReadWholeAsync(world, SettlingPasses);

        world.AssertConverged();
        world.RemoteEffects();
        await ReadWholeAsync(world);
        Assert.Empty(world.RemoteEffects());
    }
}

/// <summary>Linked files through the driver's receipts, kept copies and deletion guard, which record a file by its own identity.</summary>
public sealed class HardLinkRecoveryTests
{
    /// <summary>
    /// New versions of both names of a file, fetched in one pass, leave the two new files and nothing beside them: the
    /// replaced file was changed by nobody, though each step of replacing it moved its status change time.
    /// </summary>
    [Fact]
    public async Task NewVersionsOfBothNamesInOnePassLeaveNoConflictCopy()
    {
        await using var world = new DriverWorld();
        Directory.CreateDirectory(world.RootPath("r"));
        world.Write("r", "a.txt", Content("a", 1));
        Os.HardLink(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        var root = await DriverSteps.SyncedAsync(world);

        world.WebEdit(root, "a.txt", Content("web a", 2));
        world.WebEdit(root, "b.txt", Content("web b", 2));
        await DriverSteps.SettleAsync(world);
        await world.PassAsync();

        Assert.Equal(Content("web a", 2), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "a.txt")));
        Assert.Equal(Content("web b", 2), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "b.txt")));
        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(world.RootPath("r")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
    }

    /// <summary>
    /// A downloaded file given a second name before its receipt settles is held by the engine under its name's identity.
    /// Its receipt settles all the same, and a start does not take the file for one the engine never recorded, which would
    /// hide it from the engine and so remove it from the remote.
    /// </summary>
    [Fact]
    public async Task ADownloadLinkedBeforeItsReceiptSettlesIsKnownToTheEngine()
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        world.WebAdd(root, "down.txt", Content("down", 1));
        await DriverSteps.SettleAsync(world);
        var path = Path.Combine(world.RootPath("r"), "down.txt");
        Os.HardLink(path, Path.Combine(world.RootPath("r"), "second.txt"));
        world.Driver!.RequestLocalVerification();
        await DriverSteps.SettleAsync(world);
        world.RemoteEffects(root);

        // The receipt of the download as it stood before it settled, recorded again as a stop in between leaves it.
        using (var handle = File.OpenHandle(path))
        {
            Assert.True(ConfinedRoot.TryIdentity(handle, DriveLinux.Local.Native.Linux.Stat(handle), out var identity));
            world.Driver.Journal.LocalCommits.Record(
                root.Id,
                new LocalCommit(LocalCommitKind.NewFile, string.Empty, "down.txt", identity, PreviousIdentity: null, PreviousName: null, DriveLinux.Testing.Sha1.Of(Content("down", 1))),
                DateTimeOffset.UtcNow);
        }

        await world.RestartDriverAsync();
        await DriverSteps.SettleAsync(world);

        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A file given a second name outside the root, which no event tells of, is still held by the engine under its own
    /// identity when its folder is deleted on the web. It is paired with its copy in Trash all the same, so nothing is taken
    /// for bytes found nowhere else.
    /// </summary>
    [Fact]
    public async Task AFileLinkedSinceItWasDescribedIsPairedWithItsCopyInTrash()
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("kept.txt", Content("kept", 1)), ("d/a.txt", Content("a", 1)));
        Os.HardLink(Path.Combine(world.RootPath("r"), "d/a.txt"), Path.Combine(world.Container, "outside.txt"));

        world.WebDelete(root, "d");
        await DriverSteps.SettleAsync(world);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal("d", Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Entries()).Manifest.OriginalPath);
    }

    /// <summary>
    /// A file whose other name, outside the root, was removed since it was described is still held by the engine under its
    /// name's identity when its folder is deleted on the web. It is paired with its copy in Trash all the same.
    /// </summary>
    [Fact]
    public async Task AFileLeftWithOneNameSinceItWasDescribedIsPairedWithItsCopyInTrash()
    {
        await using var world = new DriverWorld();
        world.Write("r", "kept.txt", Content("kept", 1));
        world.Write("r", "d/a.txt", Content("a", 1));
        var outside = Path.Combine(world.Container, "outside.txt");
        Os.HardLink(Path.Combine(world.RootPath("r"), "d/a.txt"), outside);
        var root = await DriverSteps.SyncedAsync(world);
        File.Delete(outside);

        world.WebDelete(root, "d");
        await DriverSteps.SettleAsync(world);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal("d", Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Entries()).Manifest.OriginalPath);
    }

    /// <summary>
    /// A folder deleted on the web with two names of one file in it goes to the kept copies, each name proved to have its
    /// copy in Trash, so nothing is taken for bytes found nowhere else and the kept folder's space can be freed. With both
    /// names gone, the proof goes as well.
    /// </summary>
    [Fact]
    public async Task AFolderOfLinksDeletedOnTheWebIsKeptAndCanBeReclaimed()
    {
        await using var world = new DriverWorld();
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "d"));
        world.Write("r", "kept.txt", Content("kept", 1));
        world.Write("r", "d/a.txt", Content("a", 1));
        Os.HardLink(Path.Combine(world.RootPath("r"), "d/a.txt"), Path.Combine(world.RootPath("r"), "d/b.txt"));
        var root = await DriverSteps.SyncedAsync(world);

        world.WebDelete(root, "d");
        await DriverSteps.SettleAsync(world);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        var entry = Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Entries());
        var files = world.Driver.LocalClient(root.Id).Recoveries.Files(entry.Id);
        Assert.Equal(2, files.Count);
        var file = Assert.Single(files.Select(name => name.ObjectId).Distinct());
        Assert.NotNull(world.Driver.Journal.Retirements.Find(root.Id, file));
        var reclaimed = await world.Driver.AdmitTrashRecoveryAsync(
            "reclaim_recovery", root.Id, "reclaim", $$"""{"entry_id":"{{entry.Id}}","original_path":"d"}""", "test", expectedGeneration: null, Cancel);
        Assert.True(reclaimed.Operation.State == OperationState.Completed, reclaimed.Operation.Result);
        Assert.Empty(world.Driver.LocalClient(root.Id).Recoveries.Entries());
        Assert.Null(world.Driver.Journal.Retirements.Find(root.Id, file));
    }

    /// <summary>
    /// Two folders deleted on the web that each held a name of one file are two kept entries. Freeing or discarding the
    /// first leaves the second provable, and once no name is left the proof goes as well.
    /// </summary>
    [Theory]
    [InlineData("reclaim_recovery")]
    [InlineData("discard_recovery")]
    public async Task KeptFoldersThatShareAFileAreEachFreed(string kind)
    {
        await using var world = new DriverWorld();
        world.Write("r", "kept.txt", Content("kept", 1));
        world.Write("r", "monday/a.txt", Content("a", 1));
        Directory.CreateDirectory(Path.Combine(world.RootPath("r"), "tuesday"));
        Os.HardLink(Path.Combine(world.RootPath("r"), "monday/a.txt"), Path.Combine(world.RootPath("r"), "tuesday/a.txt"));
        var root = await DriverSteps.SyncedAsync(world);
        world.WebDelete(root, "monday");
        await DriverSteps.SettleAsync(world);
        world.WebDelete(root, "tuesday");
        await DriverSteps.SettleAsync(world);
        var recoveries = world.Driver!.LocalClient(root.Id).Recoveries;
        var entries = recoveries.Entries().OrderBy(entry => entry.Manifest.OriginalPath, StringComparer.Ordinal).ToList();
        Assert.Equal(["monday", "tuesday"], entries.Select(entry => entry.Manifest.OriginalPath));
        var file = Assert.Single(recoveries.Files(entries[0].Id)).ObjectId;

        await RemoveAsync(kind, entries[0].Id, "monday");
        Assert.NotNull(world.Driver.Journal.Retirements.Find(root.Id, file));
        await RemoveAsync("reclaim_recovery", entries[1].Id, "tuesday");

        Assert.Empty(recoveries.Entries());
        Assert.Null(world.Driver.Journal.Retirements.Find(root.Id, file));

        async Task RemoveAsync(string operation, string entryId, string original)
        {
            var arguments = $$"""{"entry_id":"{{entryId}}","original_path":"{{original}}"}""";
            var record = operation == "discard_recovery"
                ? world.Driver.Admit(operation, root.Id, original, arguments, "test", expectedGeneration: null)
                : (await world.Driver.AdmitTrashRecoveryAsync(operation, root.Id, original, arguments, "test", expectedGeneration: null, Cancel)).Operation;
            Assert.True(record.State == OperationState.Completed, record.Result);
        }
    }
}
