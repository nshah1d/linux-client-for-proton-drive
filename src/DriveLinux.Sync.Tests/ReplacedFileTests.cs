using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>A process that had a file open when a download replaced it can still write into the old file, and nothing it wrote may be lost.</summary>
public sealed class ReplacedFileTests
{
    /// <summary>
    /// While a process holds the replaced file its receipt stays open with the status change time the file had when it was
    /// replaced, and the file is removed once it is let go unchanged.
    /// </summary>
    [Fact]
    public async Task AReplacedFileAProcessHoldsWaitsForItToBeLetGo()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "report.txt");

        using (File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "report.txt", Content("web", 2));
            await world.PassAsync();

            Assert.Equal(Content("web", 2), File.ReadAllBytes(path));
            var receipt = Assert.Single(world.Driver!.Journal.LocalCommits.Unsettled(root.Id)).Commit;
            using var kept = File.OpenHandle(Assert.Single(Directory.GetFiles(world.RootPath("r"), ".~*")));
            var status = DriveLinux.Local.Native.Linux.Stat(kept);
            Assert.Equal((status.ChangedSeconds * 1_000_000_000) + status.ChangedNanoseconds, receipt.PreviousChanged);
        }

        await world.PassAsync();

        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
    }

    /// <summary>A rollback whose removal failed keeps its receipt at this start, so the next one finishes it rather than leaving the file hidden for good.</summary>
    [Fact]
    public async Task ARollbackWhoseRemovalFailedKeepsItsReceiptForTheNextStart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "report.txt");
        var kept = Path.Combine(world.RootPath("r"), ".~kept");
        var committed = Content("revision", 2);
        File.WriteAllBytes(kept, committed);
        var journal = world.Driver!.Journal;
        var local = world.Driver.LocalClient(root.Id).Receipts;
        var receipts = new LocalCommitReceipts(journal, root.Id, TimeProvider.System);
        var expected = Identity(path);
        var receipt = journal.LocalCommits.Record(root.Id, new LocalCommit(LocalCommitKind.Revision, string.Empty, "report.txt", Identity(kept), expected, ".~kept", DriveLinux.Testing.Sha1.Of(committed)), DateTimeOffset.UtcNow);
        var unlink = local.Unlink;
        local.Unlink = (_, _) => throw new DriveLinux.Local.Native.LinuxCallException("unlinkat", 5);

        receipts.RecoverAtStart(local, (identity, _) => identity == expected, _ => null);

        Assert.Contains(journal.LocalCommits.Unsettled(root.Id), open => open.Receipt == receipt);
        Assert.True(File.Exists(kept));

        local.Unlink = unlink;
        receipts.RecoverAtStart(local, (identity, _) => identity == expected, _ => null);

        Assert.DoesNotContain(journal.LocalCommits.Unsettled(root.Id), open => open.Receipt == receipt);
        Assert.False(File.Exists(kept));
    }

    /// <summary>
    /// A stop between a download's exchange and the end of its temporary file's record leaves that record beside the receipt.
    /// A start that spares the downloaded file, because a program holds it, does not then remove it as an abandoned one.
    /// </summary>
    [Fact]
    public async Task ADownloadAStartSparesIsNotTakenForAnAbandonedOne()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("web", 2));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "report.txt");
        var kept = Path.Combine(world.RootPath("r"), ".~kept");
        File.WriteAllBytes(kept, Content("original", 1));
        var expected = Identity(kept);
        var committed = Identity(path);
        var journal = world.Driver!.Journal;
        var local = world.Driver.LocalClient(root.Id).Receipts;
        var receipts = new LocalCommitReceipts(journal, root.Id, TimeProvider.System);
        journal.LocalCommits.BeginTemporary(root.Id, string.Empty, ".~kept", committed, DateTimeOffset.UtcNow);
        journal.LocalCommits.Record(root.Id, new LocalCommit(LocalCommitKind.Revision, string.Empty, "report.txt", committed, expected, ".~kept", DriveLinux.Testing.Sha1.Of(Content("web", 2))), DateTimeOffset.UtcNow);

        using (var program = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            receipts.RecoverAtStart(local, (identity, _) => identity == expected, _ => null);
            receipts.RemoveAbandonedTemporaries(local);

            Assert.Equal(Content("original", 1), File.ReadAllBytes(path));
            Assert.Empty(journal.LocalCommits.OpenTemporaries(root.Id));
            RandomAccess.Write(program, "unique local edit"u8, fileOffset: 0);
        }

        receipts.SettleHeld(local, _ => false, (identity, _) => identity == expected, _ => null);

        Assert.False(File.Exists(kept));
        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
    }

    /// <summary>
    /// A new file's receipt keeps nothing in the folder, so an unfinished download is removed while its receipt is still
    /// open, as every receipt is through a rebuild.
    /// </summary>
    [Fact]
    public async Task AnUnfinishedNewDownloadIsRemovedWhileItsReceiptIsOpen()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        await world.PassAsync();
        var temporary = Path.Combine(world.RootPath("r"), ".~partial");
        File.WriteAllBytes(temporary, Content("web", 1));
        var identity = Identity(temporary);
        var journal = world.Driver!.Journal;
        journal.LocalCommits.BeginTemporary(root.Id, string.Empty, ".~partial", identity, DateTimeOffset.UtcNow);
        journal.LocalCommits.Record(root.Id, new LocalCommit(LocalCommitKind.NewFile, string.Empty, "new.txt", identity, null, null, DriveLinux.Testing.Sha1.Of(Content("web", 1))), DateTimeOffset.UtcNow);

        new LocalCommitReceipts(journal, root.Id, TimeProvider.System).RemoveAbandonedTemporaries(world.Driver.LocalClient(root.Id).Receipts);

        Assert.False(File.Exists(temporary));
        Assert.Empty(journal.LocalCommits.OpenTemporaries(root.Id));
    }

    /// <summary>
    /// A new file the engine has not taken up keeps its receipt after a pass, and one a rule excludes, or with a rule on its
    /// folder, does not: the engine would never take it up, and each pass would read the whole file to ask again.
    /// </summary>
    [Theory]
    [InlineData("docs/new.txt")]
    [InlineData("docs/")]
    public async Task ANewFilesReceiptEndsUnderARuleThatExcludesIt(string rule)
    {
        var exclusions = new ExclusionScope();
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "docs/new.txt", Content("web", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var journal = world.Driver!.Journal;
        var local = world.Driver.LocalClient(root.Id).Receipts;
        var receipts = new LocalCommitReceipts(journal, root.Id, TimeProvider.System);
        journal.LocalCommits.Record(root.Id, new LocalCommit(LocalCommitKind.NewFile, "docs", "new.txt", Identity(Path.Combine(world.RootPath("r"), "docs/new.txt")), null, null, DriveLinux.Testing.Sha1.Of(Content("web", 1))), DateTimeOffset.UtcNow);

        receipts.SettleHeld(local, path => exclusions.Excludes(path, isDirectory: false), (_, _) => false, _ => null);
        Assert.Single(journal.LocalCommits.Unsettled(root.Id));

        exclusions.Rules = ExclusionRules.Parse([rule]);
        receipts.SettleHeld(local, path => exclusions.Excludes(path, isDirectory: false), (_, _) => false, _ => null);
        Assert.Empty(journal.LocalCommits.Unsettled(root.Id));
    }

    /// <summary>
    /// A start cannot say where a folder went that was renamed while the service was stopped, so the conflict of a copy in it
    /// is recorded by the pass that finds the folder, at the path the copy has there.
    /// </summary>
    [Fact]
    public async Task AConflictIsRecordedWhereTheRenamedFolderHoldsItsCopy()
    {
        const string Copy = "report (copy).txt";
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "docs/report.txt", Content("web", 2));
        world.Write("r", $"docs/{Copy}", Content("local", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var docs = Path.Combine(world.RootPath("r"), "docs");
        var journal = world.Driver!.Journal;
        var local = world.Driver.LocalClient(root.Id).Receipts;
        var receipts = new LocalCommitReceipts(journal, root.Id, TimeProvider.System);
        var committed = Identity(Path.Combine(docs, "report.txt"));
        var folder = (await world.Driver.LocalClient(root.Id).GetInfoAsync(NodeInfo<long>.Directory().WithPath("docs").WithName("docs"), Cancel)).Id;
        journal.LocalCommits.Record(
            root.Id,
            new LocalCommit(LocalCommitKind.Revision, "docs", "report.txt", committed, Identity(Path.Combine(docs, Copy)), Copy, DriveLinux.Testing.Sha1.Of(Content("web", 2)), ParentIdentity: folder),
            DateTimeOffset.UtcNow);
        Directory.Move(docs, Path.Combine(world.RootPath("r"), "renamed"));

        receipts.RecoverAtStart(local, (identity, _) => identity == committed, _ => null);
        Assert.Single(journal.LocalCommits.Unsettled(root.Id));
        Assert.Empty(journal.Conflicts.Open(root.Id));

        await DriverSteps.SettleAsync(world);
        Assert.Empty(journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal($"renamed/{Copy}", Assert.Single(journal.Conflicts.Open(root.Id)).RecoveryPath);
    }

    /// <summary>
    /// A start whose root path leads to other storage reads every file a stop left as gone, so it leaves the stop's records
    /// alone, and the first pass that proves the root settles them against the files they describe.
    /// </summary>
    [Fact]
    public async Task AStartOnOtherStorageLeavesWhatAStopLeftForThePassThatProvesTheRoot()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = world.RootPath("r");
        var temporary = Path.Combine(path, ".~partial");
        File.WriteAllBytes(temporary, Content("partial", 1));
        world.Driver!.Journal.LocalCommits.BeginTemporary(root.Id, string.Empty, ".~partial", Identity(temporary), DateTimeOffset.UtcNow);
        await world.StopDriverAsync();
        Directory.Move(path, path + ".away");
        Directory.CreateDirectory(path);

        await world.StartFromStateAsync(world.StateDirectory);

        Assert.Single(world.Driver!.Journal.LocalCommits.OpenTemporaries(root.Id));
        Directory.Delete(path);
        Directory.Move(path + ".away", path);
        await world.PassAsync();

        Assert.Empty(world.Driver.Journal.LocalCommits.OpenTemporaries(root.Id));
        Assert.False(File.Exists(temporary));
    }

    private static long Identity(string path)
    {
        using var handle = File.OpenHandle(path);
        Assert.True(ConfinedRoot.TryIdentity(handle, DriveLinux.Local.Native.Linux.Stat(handle), out var identity));
        return identity;
    }

    /// <summary>A writer that puts the modification time back leaves the file reading as it was replaced, so only the status change time can find its edit.</summary>
    [Fact]
    public Task ALateWriteThatPutsTheModificationTimeBackReachesProtonAsAConflictCopy() =>
        ALateWriteReachesProtonAsAConflictCopyAsync(listedBeforeItSettles: false);

    /// <summary>
    /// A whole read of the root between that write and the settling, as an hourly check makes, finds the edit in the kept
    /// file and does not take it for what the file held when it was replaced.
    /// </summary>
    [Fact]
    public Task ALateWriteListedBeforeItSettlesReachesProtonAsAConflictCopy() =>
        ALateWriteReachesProtonAsAConflictCopyAsync(listedBeforeItSettles: true);

    private static async Task ALateWriteReachesProtonAsAConflictCopyAsync(bool listedBeforeItSettles)
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        var path = Path.Combine(world.RootPath("r"), "report.txt");

        // A time a DateTime holds exactly, so the writer below can put it back to the nanosecond.
        var stamp = DateTime.UtcNow.AddSeconds(-5);
        File.SetLastWriteTimeUtc(path, stamp);
        await world.StartDriverAsync();
        await world.PassAsync();
        var late = System.Text.Encoding.ASCII.GetBytes(new string('L', File.ReadAllBytes(path).Length));

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "report.txt", Content("web", 2));
            await world.PassAsync();
            await Task.Delay(20, Cancel);
            RandomAccess.Write(handle, late, fileOffset: 0);
            File.SetLastWriteTimeUtc(handle, stamp);
        }

        if (listedBeforeItSettles)
        {
            world.Driver!.RequestLocalVerification();
        }

        await world.PassAsync();
        await world.PassAsync();

        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.Equal(late, File.ReadAllBytes(copy));
        Assert.Contains(world.RemoteTree(root).Root.Children, node => node.Name.Contains("Edit conflict", StringComparison.Ordinal) && node.Content.AsSpan().SequenceEqual(late));
    }

    /// <summary>
    /// A second web edit, made while a process holds the file the first one replaced, leaves that file's receipt naming a
    /// committed file the path no longer holds. What the process wrote is given back at the next start, as after a pass.
    /// </summary>
    [Fact]
    public Task ALateWriteToAFileReplacedTwiceComesBackAtTheNextStart() =>
        ALateWriteComesBackAfterAStartAsync(replacedTwice: true, rebuilt: false, heldThroughTheStart: false);

    /// <summary>A process that holds that file through the start may yet write to it, so its receipt stays open for a later pass.</summary>
    [Fact]
    public Task ALateWriteToAFileReplacedTwiceAndHeldThroughAStartComesBack() =>
        ALateWriteComesBackAfterAStartAsync(replacedTwice: true, rebuilt: false, heldThroughTheStart: true);

    /// <summary>
    /// A start that rebuilds a damaged engine state adopts the files at their paths and reads no hidden name, so the receipt
    /// of a replaced file outlives the adoption.
    /// </summary>
    [Fact]
    public Task ALateWriteToAReplacedFileComesBackWhenTheEnginesStateIsRebuilt() =>
        ALateWriteComesBackAfterAStartAsync(replacedTwice: false, rebuilt: true, heldThroughTheStart: false);

    private static async Task ALateWriteComesBackAfterAStartAsync(bool replacedTwice, bool rebuilt, bool heldThroughTheStart)
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "report.txt");
        var web = Content("web", 2);

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "report.txt", web);
            await world.PassAsync();
            if (replacedTwice)
            {
                web = Content("web", 3);
                world.WebEdit(root, "report.txt", web);
                await world.PassAsync();
            }

            Assert.Equal(web, File.ReadAllBytes(path));
            await world.StopDriverAsync();
            if (rebuilt)
            {
                IntegrityTests.Damage(Path.Combine(world.StateDirectory, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "LocalAdapter.sqlite"));
            }

            if (heldThroughTheStart)
            {
                await world.StartFromStateAsync(world.StateDirectory);
                await world.PassAsync();
            }

            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        if (!heldThroughTheStart)
        {
            await world.StartFromStateAsync(world.StateDirectory);
        }

        // The copy is made as a pass that settled ends, so it is sent by one after it.
        await DriverSteps.SettleAsync(world);
        await world.PassAsync();
        await DriverSteps.SettleAsync(world);

        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(rebuilt ? 1 : 0, world.Driver.Journal.Quarantines.OfRoot(root.Id).Count);
        Assert.Equal(web, File.ReadAllBytes(path));
        Assert.Contains(world.RemoteTree(root).Root.Children, node => System.Text.Encoding.ASCII.GetString(node.Content).StartsWith("unique local edit", StringComparison.Ordinal));
    }

    /// <summary>A folder renamed while a process holds a file replaced in it takes the kept file along, and what the process writes comes back in the folder.</summary>
    [Fact]
    public Task ALateWriteComesBackInAFolderRenamedMeanwhile() =>
        ALateWriteComesBackInAFolderThatMovedAsync("renamed", world => Directory.Move(world.RootPath("r") + "/docs", world.RootPath("r") + "/renamed"));

    /// <summary>The engine renames the folder on disk itself when it was renamed on the web.</summary>
    [Fact]
    public Task ALateWriteComesBackInAFolderRenamedOnTheWeb() =>
        ALateWriteComesBackInAFolderThatMovedAsync("renamed", world => world.WebRename(world.Registry.Roots().Single(), "docs", "renamed"));

    [Fact]
    public Task ALateWriteComesBackInAFolderMovedIntoAnother() =>
        ALateWriteComesBackInAFolderThatMovedAsync("other/docs", world => Directory.Move(world.RootPath("r") + "/docs", world.RootPath("r") + "/other/docs"));

    /// <summary>The folder that took the name is not the one the file was replaced in, though the path leads to it.</summary>
    [Fact]
    public Task ALateWriteComesBackInARenamedFolderWhoseNameWasTaken() =>
        ALateWriteComesBackInAFolderThatMovedAsync("renamed", RenameAndTakeTheName);

    /// <summary>A start has no watch yet to say where the folder went, so its receipt waits for the pass.</summary>
    [Fact]
    public Task ALateWriteComesBackInAFolderRenamedWhileStopped() =>
        ALateWriteComesBackInAFolderThatMovedAsync("renamed", RenameAndTakeTheName, whileStopped: true);

    private static void RenameAndTakeTheName(DriverWorld world)
    {
        Directory.Move(world.RootPath("r") + "/docs", world.RootPath("r") + "/renamed");
        world.Write("r", "docs/new.txt", Content("new", 1));
    }

    private static async Task ALateWriteComesBackInAFolderThatMovedAsync(string folder, Action<DriverWorld> move, bool whileStopped = false)
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("docs/report.txt", Content("original", 1)), ("other/keep.txt", Content("keep", 1)));
        var top = world.RootPath("r");

        using (var handle = File.OpenHandle(top + "/docs/report.txt", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "docs/report.txt", Content("web", 2));
            await world.PassAsync();
            Assert.Single(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
            if (whileStopped)
            {
                await world.StopDriverAsync();
            }

            move(world);
            if (whileStopped)
            {
                await world.StartFromStateAsync(world.StateDirectory);
            }

            await DriverSteps.SettleAsync(world);
            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        // The copy is made as a pass that settled ends, so it is sent by one after it.
        await world.PassAsync();
        await world.PassAsync();
        await DriverSteps.SettleAsync(world);

        var copy = Assert.Single(Directory.GetFiles(top, "*Edit conflict*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(top, folder), Path.GetDirectoryName(copy));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
        Assert.Equal(Content("web", 2), File.ReadAllBytes(Path.Combine(top, folder, "report.txt")));
        Assert.Empty(Directory.GetFiles(top, ".~*", SearchOption.AllDirectories));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.StartsWith(folder + "/report", Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id)).RecoveryPath, StringComparison.Ordinal);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A folder moved out of the root, as into a desktop's Trash, takes the kept file along. Nothing says it will not come
    /// back, so its receipt waits, and what a process wrote meanwhile is given back once the folder has returned.
    /// </summary>
    [Fact]
    public async Task ALateWriteComesBackWithAFolderThatLeftTheRootAndReturned()
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("docs/report.txt", Content("original", 1)), ("keep.txt", Content("keep", 1)));
        var docs = world.RootPath("r") + "/docs";
        var outside = world.RootPath("r") + ".outside";

        using (var handle = File.OpenHandle(docs + "/report.txt", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "docs/report.txt", Content("web", 2));
            await world.PassAsync();
            Directory.Move(docs, outside);
            await DriverSteps.SettleAsync(world);
            await world.PassAsync();
            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        Directory.Move(outside, docs);
        await DriverSteps.SettleAsync(world);
        await world.PassAsync();
        await world.PassAsync();
        await DriverSteps.SettleAsync(world);

        var copy = Assert.Single(Directory.GetFiles(docs, "*Edit conflict*"));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(docs, ".~*"));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A rule that excludes a file whose replaced version a process holds makes the engine forget both, so nothing is left to
    /// roll back and the receipt does not wait for the rule to go.
    /// </summary>
    [Fact]
    public async Task ALateWriteComesBackUnderARuleThatExcludesTheFile()
    {
        await using var world = new DriverWorld();
        var root = await DriverSteps.SyncedAsync(world, ("report.txt", Content("original", 1)), ("keep.txt", Content("keep", 1)));
        var path = world.RootPath("r") + "/report.txt";

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "report.txt", Content("web", 2));
            await world.PassAsync();
            await world.Driver!.AdmitSetExclusionsAsync(root.Id, ["report.txt"], "rule-report", """{"rules":["report.txt"]}""", "test", expectedGeneration: null, Cancel);
            await world.PassAsync();
            await world.PassAsync();
            RandomAccess.Write(handle, "unique local edit"u8, fileOffset: 0);
        }

        await world.PassAsync();
        await world.PassAsync();

        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(world.RootPath("r"), ".~*"));
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(Content("web", 2), File.ReadAllBytes(path));
    }

    /// <summary>Bytes written to the replaced file are neither the revision nor uploaded, so they come back as a conflict copy that synchronises.</summary>
    [Fact]
    public async Task ALateWriteToAReplacedFileReachesTheRemoteAsAConflictCopy()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "report.txt", Content("original", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "report.txt");
        var late = "unique local edit"u8.ToArray();

        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            world.WebEdit(root, "report.txt", Content("web", 2));
            await world.PassAsync();
            await Task.Delay(20, Cancel);
            RandomAccess.Write(handle, late, fileOffset: 0);
        }

        await world.PassAsync();
        await world.PassAsync();

        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.StartsWith("unique local edit", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(copy)), StringComparison.Ordinal);
        Assert.Empty(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
        Assert.Equal(Content("web", 2), File.ReadAllBytes(path));
        var conflict = Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(LocalCommitReceipts.EditConflictKind, conflict.Kind);
        var tree = world.RemoteTree(root);
        Assert.Contains(tree.Root.Children, node => node.Name.Contains("Edit conflict", StringComparison.Ordinal) && System.Text.Encoding.ASCII.GetString(node.Content).StartsWith("unique local edit", StringComparison.Ordinal));
    }
}
