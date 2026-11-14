using System.Text;
using System.Text.Json;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

public sealed class MoveTests
{
    [Fact]
    public async Task RenameAndMoveKeepIdentity()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "x");
        Directory.CreateDirectory(tree.Full("d"));
        var file = await tree.FileInfoAsync("a.txt");
        var directory = await tree.DirectoryInfoAsync("d");

        await tree.Client.MoveAsync(file, NodeInfo<long>.File().WithName("b.txt"), Cancel);
        var renamed = await tree.FileInfoAsync("b.txt");
        await tree.Client.MoveAsync(renamed, FileAt("d/b.txt").WithParentId(directory.Id), Cancel);
        var moved = await tree.FileInfoAsync("d/b.txt");

        Assert.Equal(file.Id, renamed.Id);
        Assert.Equal(file.Id, moved.Id);
        Assert.Equal(directory.Id, moved.ParentId);
        Assert.False(File.Exists(tree.Full("a.txt")));
    }

    [Fact]
    public async Task BatchMoveIntoAFolderKeepsIdentities()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "a");
        tree.Write("b.txt", "b");
        Directory.CreateDirectory(tree.Full("into"));
        var sources = new[] { await tree.FileInfoAsync("a.txt"), await tree.FileInfoAsync("b.txt") };
        var folder = await tree.DirectoryInfoAsync("into");

        await tree.Client.MoveAsync(sources, folder, Cancel);

        Assert.Equal(sources[0].Id, (await tree.FileInfoAsync("into/a.txt")).Id);
        Assert.Equal(sources[1].Id, (await tree.FileInfoAsync("into/b.txt")).Id);
        Assert.Equal(folder.Id, (await tree.FileInfoAsync("into/b.txt")).ParentId);
    }

    [Fact]
    public async Task MoveNeverOverwrites()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "a");
        tree.Write("b.txt", "b");
        var file = await tree.FileInfoAsync("a.txt");

        Assert.Equal(FileSystemErrorCode.DuplicateName, await FailureOf(() => tree.Client.MoveAsync(file, NodeInfo<long>.File().WithName("b.txt"), Cancel)));
        Assert.Equal("a", await File.ReadAllTextAsync(tree.Full("a.txt"), Cancel));
        Assert.Equal("b", await File.ReadAllTextAsync(tree.Full("b.txt"), Cancel));
    }

    [Fact]
    public async Task MoveOfAChangedFileIsRefused()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "a");
        var file = await tree.FileInfoAsync("a.txt");
        await File.AppendAllTextAsync(tree.Full("a.txt"), " changed", Cancel);

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => tree.Client.MoveAsync(file, NodeInfo<long>.File().WithName("b.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("a.txt")));
    }
}

public sealed class DeleteTests
{
    /// <summary>
    /// A manifest placed in the recovery area by anything but the client cannot make room in its budget: a negative size
    /// counts as nothing, so a deletion beyond the budget is still refused and its file stays where it is.
    /// </summary>
    [Fact]
    public async Task AForgedManifestCannotMakeRoomInTheRecoveryBudget()
    {
        using var tree = new TestTree();
        tree.Write("kept.txt", new string('k', 2000));
        tree.Write("next.txt", new string('n', 1500));
        tree.Client.Recovery.BudgetBytes = 3000;
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("kept.txt"), Cancel);
        var forged = tree.Full($"{RecoveryArea.FolderName}/{RecoveryArea.EntriesFolderName}/forged");
        Directory.CreateDirectory(forged);
        File.WriteAllText(Path.Combine(forged, "x.txt"), "x");
        File.WriteAllText(Path.Combine(forged, "manifest.json"), JsonSerializer.Serialize(
            new RecoveryManifest("x.txt", 1, false, -1_000_000, DateTime.UtcNow, DateTime.UtcNow, RecoveryReason.EngineDeletion)));

        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("next.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("next.txt")));
    }

    /// <summary>
    /// A manifest claiming the largest size there is cannot wrap the budget's total round to room: the deletion beyond the
    /// budget is still refused and its file stays where it is.
    /// </summary>
    [Fact]
    public async Task AManifestAtTheLargestSizeCannotWrapTheRecoveryBudget()
    {
        using var tree = new TestTree();
        tree.Write("kept.txt", "k");
        tree.Write("next.txt", "n");
        tree.Client.Recovery.BudgetBytes = 3000;
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("kept.txt"), Cancel);
        var forged = tree.Full($"{RecoveryArea.FolderName}/{RecoveryArea.EntriesFolderName}/forged");
        Directory.CreateDirectory(forged);
        File.WriteAllText(Path.Combine(forged, "x.txt"), "x");
        File.WriteAllText(Path.Combine(forged, "manifest.json"), JsonSerializer.Serialize(
            new RecoveryManifest("x.txt", 1, false, long.MaxValue, DateTime.UtcNow, DateTime.UtcNow, RecoveryReason.EngineDeletion)));

        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("next.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("next.txt")));
    }

    /// <summary>
    /// A kept file whose writer still holds it open after it was moved into the area, and goes on growing it, counts at
    /// the bytes it holds at the next admission: the deletion its growth leaves no room for is refused.
    /// </summary>
    [Fact]
    public async Task AKeptFileThatGrowsAfterItsRemovalCountsAtItsSize()
    {
        using var tree = new TestTree();
        tree.Write("kept.txt", "k");
        tree.Write("next.txt", new string('n', 100));
        tree.Client.Recovery.BudgetBytes = 3000;
        await using var writer = new FileStream(tree.Full("kept.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("kept.txt"), Cancel);
        writer.Seek(0, SeekOrigin.End);
        await writer.WriteAsync(Encoding.ASCII.GetBytes(new string('g', 2950)), Cancel);
        await writer.FlushAsync(Cancel);

        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("next.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("next.txt")));
    }

    /// <summary>
    /// A kept file grown through the area's own path, which no writer held when it moved in, is counted once the area's
    /// measure has stood its lifetime: until then deletions are admitted on the measure as it stands, so the area is
    /// not read whole for each of them, and after it the deletion the growth leaves no room for is refused.
    /// </summary>
    [Fact]
    public async Task AKeptFileGrownThroughTheAreaCountsOnceTheMeasureHasStoodItsLifetime()
    {
        var clock = new SteppedClock();
        using var tree = new TestTree(clock);
        tree.Write("kept.txt", "k");
        tree.Write("first.txt", new string('f', 10));
        tree.Write("second.txt", new string('s', 10));
        tree.Client.Recovery.BudgetBytes = 3000;
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("kept.txt"), Cancel);
        var entry = Assert.Single(Directory.GetDirectories(tree.Full($"{RecoveryArea.FolderName}/{RecoveryArea.EntriesFolderName}")));
        await File.AppendAllTextAsync(Path.Combine(entry, "kept.txt"), new string('g', 2994), Cancel);

        await tree.Client.DeleteAsync(await tree.FileInfoAsync("first.txt"), Cancel);
        clock.Timestamp += RecoveryArea.MeasureLifetime.Ticks;

        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("second.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("second.txt")));
    }

    /// <summary>
    /// A kept directory grown after its removal, by a writer that held a file beneath it when it moved in, is counted once
    /// the area's measure has stood its lifetime, as growth through the area's own path is: until then deletions are
    /// admitted on the measure as it stands, and after it the deletion the growth leaves no room for is refused.
    /// </summary>
    [Fact]
    public async Task AKeptDirectoryGrownAfterItsRemovalCountsOnceTheMeasureHasStoodItsLifetime()
    {
        var clock = new SteppedClock();
        using var tree = new TestTree(clock);
        tree.Write("d/log.txt", "k");
        tree.Write("first.txt", new string('f', 10));
        tree.Write("second.txt", new string('s', 10));
        tree.Client.Recovery.BudgetBytes = 3000;
        await using var writer = new FileStream(tree.Full("d/log.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await tree.Client.DeleteAsync(await tree.DirectoryInfoAsync("d"), Cancel);
        writer.Seek(0, SeekOrigin.End);
        await writer.WriteAsync(Encoding.ASCII.GetBytes(new string('g', 2985)), Cancel);
        await writer.FlushAsync(Cancel);

        await tree.Client.DeleteAsync(await tree.FileInfoAsync("first.txt"), Cancel);
        clock.Timestamp += RecoveryArea.MeasureLifetime.Ticks;

        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("second.txt"), Cancel)));
        Assert.True(File.Exists(tree.Full("second.txt")));
    }

    /// <summary>
    /// Discarding an entry makes room at the next admission, within the measure's lifetime: the entries directory has
    /// changed, so the area is measured whole again.
    /// </summary>
    [Fact]
    public async Task DiscardingAnEntryMakesRoomAtTheNextAdmission()
    {
        var clock = new SteppedClock();
        using var tree = new TestTree(clock);
        tree.Write("big.txt", new string('b', 2000));
        tree.Write("next.txt", new string('n', 1500));
        tree.Client.Recovery.BudgetBytes = 3000;
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("big.txt"), Cancel);
        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, await FailureOf(async () => await tree.Client.DeleteAsync(await tree.FileInfoAsync("next.txt"), Cancel)));

        tree.Client.Recoveries.Discard(Assert.Single(tree.Client.Recoveries.Entries()).Id, "big.txt");
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("next.txt"), Cancel);

        Assert.False(File.Exists(tree.Full("next.txt")));
        Assert.Equal("next.txt", Assert.Single(tree.Client.Recoveries.Entries()).Manifest.OriginalPath);
    }

    /// <summary>A clock whose monotonic timestamp moves only when a test moves it, in ticks.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        public long Timestamp { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Timestamp;
    }

    [Fact]
    public async Task DeletedFileIsKeptInTheRecoveryArea()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "precious");
        var file = await tree.FileInfoAsync("d/f.txt");

        await tree.Client.DeleteAsync(file, Cancel);

        Assert.False(File.Exists(tree.Full("d/f.txt")));
        var entry = Assert.Single(Directory.GetDirectories(tree.Full($"{RecoveryArea.FolderName}/Recovery")));
        Assert.Equal("precious", await File.ReadAllTextAsync(Path.Combine(entry, "f.txt"), Cancel));
        var manifest = JsonSerializer.Deserialize<RecoveryManifest>(await File.ReadAllTextAsync($"{entry}.manifest.json", Cancel))!;
        Assert.Equal("d/f.txt", manifest.OriginalPath);
        Assert.Equal(file.Id, manifest.Identity);
        Assert.Equal(RecoveryReason.EngineDeletion, manifest.Reason);
        Assert.Equal(8, manifest.Size);
    }

    [Fact]
    public async Task DeletedDirectoryIsKeptWhole()
    {
        using var tree = new TestTree();
        tree.Write("d/e/x.txt", "deep");
        tree.Write("d/y.txt", "shallow");
        var directory = await tree.DirectoryInfoAsync("d");

        await tree.Client.DeleteAsync(directory, Cancel);

        Assert.False(Directory.Exists(tree.Full("d")));
        var entry = Assert.Single(Directory.GetDirectories(tree.Full($"{RecoveryArea.FolderName}/Recovery")));
        Assert.Equal("deep", await File.ReadAllTextAsync(Path.Combine(entry, "d/e/x.txt"), Cancel));
        Assert.Equal("shallow", await File.ReadAllTextAsync(Path.Combine(entry, "d/y.txt"), Cancel));
    }

    [Fact]
    public async Task DeletionOfAReplacedObjectIsRefused()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "first");
        var stale = await tree.FileInfoAsync("f.txt");
        File.Delete(tree.Full("f.txt"));
        tree.Write("f.txt", "second");

        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.Client.DeleteAsync(stale, Cancel)));
        Assert.Equal("second", await File.ReadAllTextAsync(tree.Full("f.txt"), Cancel));
    }

    [Fact]
    public async Task PermanentDeletionIsRefused()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "x");
        var file = await tree.FileInfoAsync("f.txt");

        await Assert.ThrowsAsync<NotSupportedException>(() => tree.Client.DeletePermanentlyAsync(file, Cancel));
        Assert.True(File.Exists(tree.Full("f.txt")));
    }
}

public sealed class ReadTests
{
    [Fact]
    public async Task UploadReadsTheVerifiedObjectAndReportsChanges()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "content");
        var file = await tree.FileInfoAsync("f.txt");

        await using var source = await tree.Client.OpenFileForReadingAsync(file, Cancel);
        var checksum = await source.GetContentChecksumAsync(Cancel);
        using var read = new MemoryStream();
        await source.CopyContentToAsync(read, Cancel);

        Assert.Equal(Sha1Of(Encoding.UTF8.GetBytes("content")), checksum.Sha1!.Value.ToArray());
        Assert.Equal("content", Encoding.UTF8.GetString(read.ToArray()));
        await using var content = source.GetContentStream();
        Assert.True(source.TryGetFileHasChanged(out var unchanged));
        Assert.False(unchanged);
        Assert.True(Assert.IsAssignableFrom<ISourceContent>(content).StillAsOpened);

        await File.AppendAllTextAsync(tree.Full("f.txt"), " grown", Cancel);
        Assert.True(source.TryGetFileHasChanged(out var changed));
        Assert.True(changed);
        Assert.False(((ISourceContent)content).StillAsOpened);
    }

    [Fact]
    public async Task ReadFollowsTheOpenedObjectWhenThePathIsReplaced()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "original");
        var file = await tree.FileInfoAsync("f.txt");

        await using var source = await tree.Client.OpenFileForReadingAsync(file, Cancel);
        File.Move(tree.Full("f.txt"), tree.Full("elsewhere.txt"));
        tree.Write("f.txt", "replacement");
        using var reader = new StreamReader(source.GetContentStream());

        Assert.Equal("original", await reader.ReadToEndAsync(Cancel));
    }

    [Fact]
    public async Task ReadRefusesStaleMetadata()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "content");
        var file = await tree.FileInfoAsync("f.txt");
        await File.AppendAllTextAsync(tree.Full("f.txt"), " changed", Cancel);

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => tree.Client.OpenFileForReadingAsync(file, Cancel)));
    }
}
