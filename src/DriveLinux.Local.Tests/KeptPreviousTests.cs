using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// A download's revision keeps the file it replaces under a hidden name until the engine holds the revision. A process that
/// had that file open can still write into it, so settling it must lose nothing that process wrote.
/// </summary>
public sealed class KeptPreviousTests
{
    private static readonly byte[] Revision = "remote revision"u8.ToArray();

    private sealed class Log : ILocalCommitLog
    {
        public LocalCommit? Commit { get; private set; }

        public long Record(LocalCommit commit)
        {
            Commit = commit;
            return 1;
        }

        public void MovePrevious(long receipt, string previousName) => Commit = Commit! with { PreviousName = previousName };

        public void RecordPreviousChanged(long receipt, long changed) => Commit = Commit! with { PreviousChanged = changed };

        public long BeginTemporary(string parentPath, string name, long identity) => 1;

        public void EndTemporary(long record)
        {
        }
    }

    /// <summary>Replaces a file with a downloaded revision, with its receipt in the returned log.</summary>
    private static async Task<Log> ReplaceAsync(TestTree tree, string name)
    {
        var log = new Log();
        tree.Client.CommitLog = log;
        var original = await tree.FileInfoAsync(name);
        await using var revision = await tree.Client.CreateRevisionAsync(original, Revision.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel);
        await revision.WriteContentAsync(new MemoryStream(Revision), FileContentChecksum.Empty, Cancel);
        await revision.FinishAsync(FileContentChecksum.Empty, Cancel);
        return log;
    }

    private static SafeWriter Writer(TestTree tree, string name) => new(File.OpenHandle(tree.Full(name), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete));

    private sealed class SafeWriter(Microsoft.Win32.SafeHandles.SafeFileHandle handle) : IDisposable
    {
        public void Write(string text) => RandomAccess.Write(handle, System.Text.Encoding.ASCII.GetBytes(text), fileOffset: 0);

        public void Dispose() => handle.Dispose();
    }

    [Fact]
    public async Task AKeptFileNothingChangedIsRemoved()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;

        Assert.Equal((KeptPreviousOutcome.Done, (string?)null), tree.Client.Receipts.SettleKeptPrevious(commit));

        Assert.False(File.Exists(tree.Full(commit.PreviousName!)));
        Assert.Equal(["report.txt"], Directory.GetFiles(tree.RootPath).Select(Path.GetFileName));
    }

    /// <summary>A writer still holding the file may yet write into it, so nothing about it can be decided.</summary>
    [Fact]
    public async Task AKeptFileAProcessHoldsOpenStaysUntilItIsLet()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        LocalCommit commit;
        using (Writer(tree, "report.txt"))
        {
            commit = (await ReplaceAsync(tree, "report.txt")).Commit!;

            Assert.Equal(KeptPreviousOutcome.InUse, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
            Assert.True(File.Exists(tree.Full(commit.PreviousName!)));
        }

        Assert.Equal(KeptPreviousOutcome.Done, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
        Assert.False(File.Exists(tree.Full(commit.PreviousName!)));
    }

    [Fact]
    public async Task ALateWriteThroughAnOldHandleSurvivesAsAVisibleConflict()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        LocalCommit commit;
        using (var writer = Writer(tree, "report.txt"))
        {
            commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
            await Task.Delay(20, Cancel);
            writer.Write("unique local edit");
        }

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Contains("Edit conflict", preservedAs!, StringComparison.Ordinal);
        Assert.Equal("unique local edit", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
        Assert.False(File.Exists(tree.Full(commit.PreviousName!)));
        Assert.Equal("remote revision", await File.ReadAllTextAsync(tree.Full("report.txt"), Cancel));
    }

    /// <summary>A writer that puts the modification time back cannot put back the status change time, so its edit survives.</summary>
    [Fact]
    public async Task ALateWriteThatPutsTheModificationTimeBackSurvives()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var stamp = DateTime.UtcNow.AddSeconds(-5);
        File.SetLastWriteTimeUtc(tree.Full("report.txt"), stamp);
        LocalCommit commit;
        using (var handle = File.OpenHandle(tree.Full("report.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
            await Task.Delay(20, Cancel);
            RandomAccess.Write(handle, "MY EDIT!"u8, 0);
            DriveLinux.Local.Native.Linux.SetModificationTime(handle, stamp);
        }

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("MY EDIT!", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
    }

    /// <summary>A receipt with a size and no status change time was stopped before that was recorded, so nothing shows the file is unchanged and it is kept.</summary>
    [Fact]
    public async Task AReceiptStoppedBeforeItsStatusChangeTimeKeepsTheFile()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit! with { PreviousChanged = null };

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("original", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
    }

    /// <summary>A receipt from before the replaced file's version was recorded still takes the lease.</summary>
    [Fact]
    public async Task AReceiptWithNoVersionIsSettledUnderTheLeaseAlone()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        LocalCommit commit;
        using (Writer(tree, "report.txt"))
        {
            commit = (await ReplaceAsync(tree, "report.txt")).Commit! with { PreviousSize = null, PreviousModified = null };

            Assert.Equal(KeptPreviousOutcome.InUse, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
        }

        Assert.Equal(KeptPreviousOutcome.Done, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
        Assert.False(File.Exists(tree.Full(commit.PreviousName!)));
    }

    /// <summary>A crash between a rollback's exchange and its removal leaves the committed file at the kept name, which only the next start's rollback can remove.</summary>
    [Fact]
    public async Task ARollbackACrashStoppedIsFinishedAtTheNextStart()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        var path = tree.Full("report.txt");
        var kept = tree.Full(commit.PreviousName!);
        File.Move(path, path + ".aside");
        File.Move(kept, path);
        File.Move(path + ".aside", kept);

        Assert.Equal(RollBackOutcome.RolledBack, tree.Client.Receipts.RollBackRevision(commit));

        Assert.False(File.Exists(kept));
        Assert.Equal("original", await File.ReadAllTextAsync(path, Cancel));
    }

    /// <summary>The committed file written to while a stopped rollback left it at the kept name holds bytes that are nobody's copy, so it comes back under an edit-conflict name.</summary>
    [Fact]
    public async Task ACommittedFileChangedAtTheKeptNameComesBackAsAConflictCopy()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        var path = tree.Full("report.txt");
        var kept = tree.Full(commit.PreviousName!);
        File.Move(path, path + ".aside");
        File.Move(kept, path);
        File.Move(path + ".aside", kept);
        File.WriteAllText(kept, "changed while hidden");

        Assert.Equal(RollBackOutcome.LeftStanding, tree.Client.Receipts.RollBackRevision(commit));

        Assert.False(File.Exists(kept));
        var copy = Assert.Single(Directory.GetFiles(tree.RootPath, "*Edit conflict*"));
        Assert.Equal("changed while hidden", await File.ReadAllTextAsync(copy, Cancel));
        Assert.Equal("original", await File.ReadAllTextAsync(path, Cancel));
    }

    /// <summary>A path holding something else, with the kept name still holding the previous file, is not a rollback the client finished.</summary>
    [Fact]
    public async Task ARevisionWhosePathHoldsAnotherFileIsLeftStanding()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        var path = tree.Full("report.txt");
        File.Delete(path);
        File.WriteAllText(path, "written since");

        Assert.Equal(RollBackOutcome.LeftStanding, tree.Client.Receipts.RollBackRevision(commit));

        Assert.True(File.Exists(tree.Full(commit.PreviousName!)));
        Assert.Equal("written since", await File.ReadAllTextAsync(path, Cancel));
    }

    /// <summary>A failure removing what a stopped rollback left that may pass keeps the receipt open, and a later pass finishes the removal.</summary>
    [Fact]
    public async Task AFailedRemovalOfWhatARollbackLeftIsTriedAgain()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        var path = tree.Full("report.txt");
        var kept = tree.Full(commit.PreviousName!);
        File.Move(path, path + ".aside");
        File.Move(kept, path);
        File.Move(path + ".aside", kept);
        var unlink = tree.Client.Receipts.Unlink;
        tree.Client.Receipts.Unlink = (_, _) => throw new DriveLinux.Local.Native.LinuxCallException("unlinkat", 5);

        Assert.Equal(RollBackOutcome.TryAgain, tree.Client.Receipts.RollBackRevision(commit));
        Assert.True(File.Exists(kept));

        tree.Client.Receipts.Unlink = unlink;
        Assert.Equal(KeptPreviousOutcome.Done, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
        Assert.False(File.Exists(kept));
        Assert.Equal("original", await File.ReadAllTextAsync(path, Cancel));
    }

    /// <summary>A failure that may pass leaves the receipt open, so a file that has changed is not left unseen; a file gone, replaced or on a file system with no leases ends it.</summary>
    [Fact]
    public void AFailureThatMayPassLeavesTheReceiptOpen()
    {
        foreach (var mayPass in new[] { FileSystemErrorCode.LocalStorageError, FileSystemErrorCode.FreeSpaceExceeded, FileSystemErrorCode.ReadOnlyRoot, FileSystemErrorCode.SharingViolation, FileSystemErrorCode.UnauthorizedAccess, FileSystemErrorCode.Unknown })
        {
            Assert.Equal(KeptPreviousOutcome.InUse, DownloadReceipts.AfterFailure(mayPass));
        }

        foreach (var ends in new[] { FileSystemErrorCode.PathNotFound, FileSystemErrorCode.DirectoryNotFound, FileSystemErrorCode.IdentityMismatch, FileSystemErrorCode.InvalidName })
        {
            Assert.Equal(KeptPreviousOutcome.Done, DownloadReceipts.AfterFailure(ends));
        }
    }
}
