using DriveLinux.Testing;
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

        /// <summary>Gets the commit as it was recorded before the exchange, with nothing added since.</summary>
        public LocalCommit? Recorded { get; private set; }

        public long Record(LocalCommit commit)
        {
            Commit = Recorded = commit;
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
    /// <param name="tree">The root the file is in.</param>
    /// <param name="name">The file's name at the top of the root.</param>
    /// <param name="keep">Whether the replaced file is to be kept as a copy, as the engine asks when both sides changed.</param>
    private static async Task<Log> ReplaceAsync(TestTree tree, string name, bool keep = false)
    {
        var log = new Log();
        tree.Client.CommitLog = log;
        var original = await tree.FileInfoAsync(name);
        if (keep)
        {
            original = original.WithAttributes(FileAttributes.Archive);
        }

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

    /// <summary>
    /// A kept file whose other name lies outside the root is held while a process writes to it, and what the process wrote
    /// comes back into the tree, since nobody would find it under the other name.
    /// </summary>
    [Fact]
    public async Task AKeptFileWithANameOutsideTheRootGivesBackALateWrite()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        Os.HardLink(tree.Full("report.txt"), Path.Combine(tree.Container, "outside.txt"));
        LocalCommit commit;
        using (var writer = Writer(tree, "report.txt"))
        {
            commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
            writer.Write("late write");
            Assert.Equal((KeptPreviousOutcome.InUse, (string?)null), tree.Client.Receipts.SettleKeptPrevious(commit));
        }

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("late write", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
        Assert.Equal("remote revision", await File.ReadAllTextAsync(tree.Full("report.txt"), Cancel));
    }

    /// <summary>
    /// A link made to a kept file moves its status change time and nothing else. The file still holds what was last read
    /// from it, so it is removed from its kept name and stands under the other.
    /// </summary>
    [Fact]
    public async Task AKeptFileLinkedSinceItWasReplacedIsRemovedWhenItHoldsWhatItHeld()
    {
        using var tree = new TestTree();
        var commit = await ReplaceUploadedAsync(tree);
        Os.HardLink(tree.Full(commit.PreviousName!), tree.Full("other.txt"));

        Assert.Equal((KeptPreviousOutcome.Done, (string?)null), tree.Client.Receipts.SettleKeptPrevious(commit));

        Assert.Equal(["other.txt", "report.txt"], Directory.GetFiles(tree.RootPath).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("original", await File.ReadAllTextAsync(tree.Full("other.txt"), Cancel));
    }

    /// <summary>
    /// The removal of a kept file's other name moves its status change time as a write does. The file still holds what was
    /// last read from it, so it is removed and leaves no conflict copy.
    /// </summary>
    [Fact]
    public async Task AKeptFileWhoseOtherNameWentIsRemovedWhenItHoldsWhatItHeld()
    {
        using var tree = new TestTree();
        var commit = await ReplaceLinkedAsync(tree, _ => { });

        Assert.Equal((KeptPreviousOutcome.Done, (string?)null), tree.Client.Receipts.SettleKeptPrevious(commit));

        Assert.Equal(["report.txt"], Directory.GetFiles(tree.RootPath).Select(Path.GetFileName));
    }

    /// <summary>A write through the other name, before it went, that put the modification time back is found by reading the kept file, which survives.</summary>
    [Fact]
    public async Task AKeptFileWrittenThroughANameThatWentSurvives()
    {
        using var tree = new TestTree();
        var commit = await ReplaceLinkedAsync(tree, other =>
        {
            var modified = File.GetLastWriteTimeUtc(other);
            File.WriteAllText(other, "MY EDIT!");
            File.SetLastWriteTimeUtc(other, modified);
        });

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("MY EDIT!", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
    }

    /// <summary>
    /// A listing made between a late write that put the modification time back and the settling reads the file at every name
    /// it has in the folder: the kept one, one the engine never sends, or one that goes before anything is sent. What it
    /// finds there is not taken for what the file held when it was replaced.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("report.tmp", false)]
    [InlineData("other.txt", true)]
    public async Task AKeptFileListedAfterALateWriteSurvives(string? otherName, bool otherNameGoes)
    {
        using var tree = new TestTree();
        var commit = await ReplaceUploadedAsync(tree);
        if (otherName is not null)
        {
            Os.HardLink(tree.Full(commit.PreviousName!), tree.Full(otherName));
        }

        using (var writer = Writer(tree, commit.PreviousName!))
        {
            var modified = File.GetLastWriteTimeUtc(tree.Full(commit.PreviousName!));
            writer.Write("MY EDIT!");
            File.SetLastWriteTimeUtc(tree.Full(commit.PreviousName!), modified);
        }

        await tree.ListAsync(tree.RootNode);
        Assert.Equal(DriveLinux.Testing.Sha1.Of("MY EDIT!"u8.ToArray()), tree.Client.ContentBaselines.Find(commit.PreviousIdentity!.Value)?.Sha1);
        if (otherNameGoes)
        {
            File.Delete(tree.Full(otherName!));
        }

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(commit);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("MY EDIT!", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
    }

    /// <summary>
    /// An edit read for an upload that failed is on no other machine when a download that keeps it as a copy replaces it.
    /// The client knows its digest, which says nothing of what Proton holds, so a failure to name the copy never ends in
    /// its removal.
    /// </summary>
    [Fact]
    public async Task AnEditTheEngineAskedToKeepSurvivesWhenItsCopyWasNeverNamed()
    {
        using var tree = new TestTree();
        await WriteUploadedAsync(tree);
        var log = await ReplaceAsync(tree, "report.txt", keep: true);
        Assert.NotNull(log.Recorded!.PreviousSha1);
        File.Move(tree.Full(log.Commit!.PreviousName!), tree.Full(log.Recorded.PreviousName!));

        var (outcome, preservedAs) = tree.Client.Receipts.SettleKeptPrevious(log.Recorded);

        Assert.Equal(KeptPreviousOutcome.Preserved, outcome);
        Assert.Equal("original", await File.ReadAllTextAsync(tree.Full(preservedAs!), Cancel));
    }

    /// <summary>
    /// A download replaces what the file holds, so it is not begun on what was last known of the file. A write made since
    /// that put the size and the date back refuses it, and the engine then finds both sides changed.
    /// </summary>
    [Fact]
    public async Task ARevisionOfAFileWrittenSinceItWasDescribedIsRefused()
    {
        using var tree = new TestTree();
        await WriteUploadedAsync(tree);
        var described = await tree.FileInfoAsync("report.txt");
        var path = tree.Full("report.txt");
        await tree.PastLastChangeAsync(path);
        using (var writer = Writer(tree, "report.txt"))
        {
            var modified = File.GetLastWriteTimeUtc(path);
            writer.Write("MY EDIT!");
            File.SetLastWriteTimeUtc(path, modified);
        }

        var refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(
            () => tree.Client.CreateRevisionAsync(described, Revision.Length, described.LastWriteTimeUtc, null, null!, null!, null, Cancel));

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, refused.ErrorCode);
        Assert.Equal("MY EDIT!", await File.ReadAllTextAsync(path, Cancel));
    }

    /// <summary>Writes a file a few seconds old and reads its content as an upload does, so its digest is known.</summary>
    private static async Task WriteUploadedAsync(TestTree tree)
    {
        tree.Write("report.txt", "original");
        File.SetLastWriteTimeUtc(tree.Full("report.txt"), DateTime.UtcNow.AddSeconds(-5));
        using var source = await tree.Client.OpenFileForReadingAsync(await tree.FileInfoAsync("report.txt"), Cancel);
        await source.GetContentChecksumAsync(Cancel);
    }

    /// <summary>Replaces a file whose content was read for an upload, so the digest of what it held is known.</summary>
    private static async Task<LocalCommit> ReplaceUploadedAsync(TestTree tree)
    {
        await WriteUploadedAsync(tree);
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        await tree.PastLastChangeAsync(tree.Full(commit.PreviousName!));
        return commit;
    }

    /// <summary>
    /// Replaces a file whose content was read for an upload and which has a second name, then does something through that
    /// name and removes it, so the kept file is left with one name and a status change time nobody recorded.
    /// </summary>
    private static async Task<LocalCommit> ReplaceLinkedAsync(TestTree tree, Action<string> beforeItGoes)
    {
        tree.Write("report.txt", "original");
        File.SetLastWriteTimeUtc(tree.Full("report.txt"), DateTime.UtcNow.AddSeconds(-5));
        var other = Path.Combine(tree.Container, "other.txt");
        Os.HardLink(tree.Full("report.txt"), other);
        using (var source = await tree.Client.OpenFileForReadingAsync(await tree.FileInfoAsync("report.txt"), Cancel))
        {
            await source.GetContentChecksumAsync(Cancel);
        }

        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        await tree.PastLastChangeAsync(other);
        beforeItGoes(other);
        File.Delete(other);
        return commit;
    }

    /// <summary>A receipt with a size and no status change time was stopped before that was recorded, so the file is kept, though it holds what the receipt's digest says.</summary>
    [Fact]
    public async Task AReceiptStoppedBeforeItsStatusChangeTimeKeepsTheFile()
    {
        using var tree = new TestTree();
        var commit = await ReplaceUploadedAsync(tree) with { PreviousChanged = null };
        Assert.NotNull(commit.PreviousSha1);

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

    /// <summary>
    /// A directory renamed after a file in it was replaced is followed by its identity once a watcher can say where it is.
    /// Until then nothing is decided, and the receipt is not given up with the path it recorded.
    /// </summary>
    [Fact]
    public async Task AReceiptFollowsItsDirectoryOnceItCanBePlaced()
    {
        using var tree = new TestTree();
        tree.Write("docs/report.txt", "original");
        var commit = (await ReplaceAsync(tree, "docs/report.txt")).Commit!;
        Assert.Same(commit, tree.Client.Receipts.FollowDirectory(commit));
        Directory.Move(tree.Full("docs"), tree.Full("renamed"));

        Assert.Null(tree.Client.Receipts.FollowDirectory(commit));
        Assert.Equal(KeptPreviousOutcome.InUse, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);

        // Another directory at the path does not hold the kept file, which is no sign that the file is gone.
        Directory.CreateDirectory(tree.Full("docs"));
        Assert.Null(tree.Client.Receipts.FollowDirectory(commit));
        Assert.Equal(KeptPreviousOutcome.InUse, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
        Assert.Equal(RollBackOutcome.TryAgain, tree.Client.Receipts.RollBackRevision(commit));

        // A path the watcher had before it read the last move does not lead to the directory, and nothing is decided by it.
        tree.Client.PathOfDirectory = _ => "earlier";
        Assert.Null(tree.Client.Receipts.FollowDirectory(commit));

        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1);
        watcher.Enable();
        await watcher.GetEventsAsync();
        var placed = tree.Client.Receipts.FollowDirectory(commit)!;

        Assert.Equal("renamed", placed.ParentPath);
        Assert.Equal(KeptPreviousOutcome.Done, tree.Client.Receipts.SettleKeptPrevious(placed).Outcome);
        Assert.Equal(["report.txt"], Directory.GetFiles(tree.Full("renamed")).Select(Path.GetFileName));
    }

    /// <summary>A new file's receipt keeps nothing in its directory, so it never waits for one to be placed.</summary>
    [Fact]
    public void ANewFilesReceiptWaitsForNoDirectory()
    {
        using var tree = new TestTree();
        var commit = new LocalCommit(LocalCommitKind.NewFile, "docs", "new.txt", NewIdentity: 7, PreviousIdentity: null, PreviousName: null, new byte[20], ParentIdentity: 8);

        Assert.Same(commit, tree.Client.Receipts.FollowDirectory(commit));
    }

    /// <summary>
    /// A program that opened the downloaded file before a start undoes it keeps what it writes. The previous file is back at
    /// the path at once, and the file the program holds waits under the hidden name until it is let go.
    /// </summary>
    [Fact]
    public async Task ADownloadUndoneUnderAProcessKeepsWhatItWrites()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        using (var writer = Writer(tree, "report.txt"))
        {
            Assert.Equal(RollBackOutcome.TryAgain, tree.Client.Receipts.RollBackRevision(commit));
            Assert.Equal("original", await File.ReadAllTextAsync(tree.Full("report.txt"), Cancel));
            Assert.Equal(KeptPreviousOutcome.InUse, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);
            writer.Write("unique local edit");
        }

        Assert.Equal(KeptPreviousOutcome.Done, tree.Client.Receipts.SettleKeptPrevious(commit).Outcome);

        var copy = Assert.Single(Directory.GetFiles(tree.RootPath, "*Edit conflict*"));
        Assert.Equal("unique local edit", await File.ReadAllTextAsync(copy, Cancel));
        Assert.False(File.Exists(tree.Full(commit.PreviousName!)));
        Assert.Equal("original", await File.ReadAllTextAsync(tree.Full("report.txt"), Cancel));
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

    /// <summary>
    /// A program that saves by a rename between a rollback's look at the path and its exchange has its file taken to the
    /// kept name. That file belongs to nothing the receipt names, and it comes back beside the previous one.
    /// </summary>
    [Fact]
    public async Task ASaveARollbackTookToTheKeptNameComesBackAsAConflictCopy()
    {
        using var tree = new TestTree();
        tree.Write("report.txt", "original");
        var commit = (await ReplaceAsync(tree, "report.txt")).Commit!;
        var path = tree.Full("report.txt");
        var kept = tree.Full(commit.PreviousName!);
        File.Move(kept, path, overwrite: true);
        File.WriteAllText(kept, "saved by a rename");

        Assert.Equal(RollBackOutcome.LeftStanding, tree.Client.Receipts.RollBackRevision(commit));
        Assert.Equal((KeptPreviousOutcome.Done, (string?)null), tree.Client.Receipts.SettleKeptPrevious(commit));

        Assert.False(File.Exists(kept));
        var copy = Assert.Single(Directory.GetFiles(tree.RootPath, "*Edit conflict*"));
        Assert.Equal("saved by a rename", await File.ReadAllTextAsync(copy, Cancel));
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

    /// <summary>
    /// A failure that may pass leaves the receipt open, so a file that has changed is not left unseen; a file gone, replaced
    /// or on a file system with no leases ends it. A missing directory ends only a receipt that never recorded which it was.
    /// </summary>
    [Fact]
    public void AFailureThatMayPassLeavesTheReceiptOpen()
    {
        var placeless = new LocalCommit(LocalCommitKind.Revision, "docs", "report.txt", NewIdentity: 7, PreviousIdentity: 6, ".~kept", new byte[20]);
        var placed = placeless with { ParentIdentity = 8 };
        foreach (var mayPass in new[] { FileSystemErrorCode.LocalStorageError, FileSystemErrorCode.FreeSpaceExceeded, FileSystemErrorCode.ReadOnlyRoot, FileSystemErrorCode.SharingViolation, FileSystemErrorCode.UnauthorizedAccess, FileSystemErrorCode.Unknown })
        {
            Assert.Equal(KeptPreviousOutcome.InUse, DownloadReceipts.AfterFailure(placeless, mayPass));
            Assert.Equal(KeptPreviousOutcome.InUse, DownloadReceipts.AfterFailure(placed, mayPass));
        }

        foreach (var ends in new[] { FileSystemErrorCode.PathNotFound, FileSystemErrorCode.IdentityMismatch, FileSystemErrorCode.InvalidName })
        {
            Assert.Equal(KeptPreviousOutcome.Done, DownloadReceipts.AfterFailure(placeless, ends));
            Assert.Equal(KeptPreviousOutcome.Done, DownloadReceipts.AfterFailure(placed, ends));
        }

        Assert.Equal(KeptPreviousOutcome.Done, DownloadReceipts.AfterFailure(placeless, FileSystemErrorCode.DirectoryNotFound));
        Assert.Equal(KeptPreviousOutcome.InUse, DownloadReceipts.AfterFailure(placed, FileSystemErrorCode.DirectoryNotFound));
    }
}
