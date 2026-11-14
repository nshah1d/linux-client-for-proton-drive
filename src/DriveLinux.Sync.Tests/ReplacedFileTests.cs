using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>A process that had a file open when a download replaced it can still write into the old file, and nothing it wrote may be lost.</summary>
public sealed class ReplacedFileTests
{
    /// <summary>While a process holds the replaced file its receipt stays open, and the file is removed once it is let go unchanged.</summary>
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
            Assert.Single(world.Driver!.Journal.LocalCommits.Unsettled(root.Id));
            Assert.Single(Directory.GetFiles(world.RootPath("r"), ".~*"));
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
        using var keptFile = File.OpenHandle(kept);
        var receipt = journal.LocalCommits.Record(root.Id, new LocalCommit(LocalCommitKind.Revision, string.Empty, "report.txt", Identity(kept), Identity(path), ".~kept", Sha1.Of(keptFile).ToArray()), DateTimeOffset.UtcNow);
        var unlink = local.Unlink;
        local.Unlink = (_, _) => throw new DriveLinux.Local.Native.LinuxCallException("unlinkat", 5);

        receipts.RecoverAtStart(local, _ => false, _ => null);

        Assert.Contains(journal.LocalCommits.Unsettled(root.Id), open => open.Receipt == receipt);
        Assert.True(File.Exists(kept));

        local.Unlink = unlink;
        receipts.RecoverAtStart(local, _ => false, _ => null);

        Assert.DoesNotContain(journal.LocalCommits.Unsettled(root.Id), open => open.Receipt == receipt);
        Assert.False(File.Exists(kept));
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
    public async Task ALateWriteThatPutsTheModificationTimeBackReachesProtonAsAConflictCopy()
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

        await world.PassAsync();
        await world.PassAsync();

        var copy = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*Edit conflict*"));
        Assert.Equal(late, File.ReadAllBytes(copy));
        Assert.Contains(world.RemoteTree(root).Root.Children, node => node.Name.Contains("Edit conflict", StringComparison.Ordinal) && node.Content.AsSpan().SequenceEqual(late));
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
