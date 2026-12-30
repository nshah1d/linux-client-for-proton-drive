using System.IO.MemoryMappedFiles;
using System.Text;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The kernel stamps a mapped page when it first becomes writable and not again while it stays dirty. Each case dirties a
/// page, passes it through one route that reads the file's bytes to stand for its content, then writes to the same page
/// through the same mapping: the write must be stamped, or nothing could ever find it. The file is too young for the
/// kernel's own writeback, so only the route under test can have cleaned the page.
/// </summary>
public sealed class MappedWriteTests
{
    private static readonly byte[] Bytes = Encoding.ASCII.GetBytes("BAAA");

    /// <summary>Longer than a tick of the coarse clock the kernel stamps a file with on a kernel without fine-grained times.</summary>
    private static Task ClockTickAsync() => Task.Delay(20, Cancel);

    private sealed class Mapped(MemoryMappedFile file, MemoryMappedViewAccessor view) : IDisposable
    {
        public static Mapped Of(string path)
        {
            var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
            return new Mapped(file, file.CreateViewAccessor(0, 4));
        }

        public void Write(char letter) => view.Write(0, (byte)letter);

        public void Dispose()
        {
            view.Dispose();
            file.Dispose();
        }
    }

    /// <summary>
    /// The watcher reports the file written, so its stamp advances with the page still dirty and no baseline is settled:
    /// the read for its upload is the one route left to clean the page.
    /// </summary>
    [Fact]
    public async Task AWriteAfterAFileIsReadForItsUploadMovesItsRevision()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        var read = tree.Client.ReadEntry(string.Empty, tree.RootId, "db.bin", written: true).Info!;
        await using (var source = await tree.Client.OpenFileForReadingAsync(read, Cancel))
        {
            await source.GetContentChecksumAsync(Cancel);
        }

        await ClockTickAsync();
        mapped.Write('C');

        Assert.NotEqual(read.RevisionId, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>
    /// The file was read for its upload, so its digest is known, and its modification time is put back, so its status change
    /// time alone sends it to be read again and compared.
    /// </summary>
    [Fact]
    public async Task AWriteAfterAFileIsReadToCompareItsContentMovesItsRevision()
    {
        using var tree = new TestTree();
        var pinned = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        tree.Write("db.bin", "AAAA");
        File.SetLastWriteTimeUtc(tree.Full("db.bin"), pinned);
        await using (var source = await tree.Client.OpenFileForReadingAsync(await tree.FileInfoAsync("db.bin"), Cancel))
        {
            await source.GetContentChecksumAsync(Cancel);
        }

        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        File.SetLastWriteTimeUtc(tree.Full("db.bin"), pinned);
        var compared = await tree.FileInfoAsync("db.bin");

        await ClockTickAsync();
        mapped.Write('C');

        Assert.NotEqual(compared.RevisionId, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>A file first seen while a mapping holds a dirty page has its baseline stored only once that page is written back.</summary>
    [Fact]
    public async Task AWriteAfterAFileIsFirstSeenMovesItsRevision()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        var seen = await tree.FileInfoAsync("db.bin");

        await ClockTickAsync();
        mapped.Write('C');

        Assert.NotEqual(seen.RevisionId, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>A file whose modification time moved while a mapping holds a dirty page has its new baseline stored only once that page is written back.</summary>
    [Fact]
    public async Task AWriteAfterAFileIsSeenWithNewTimesMovesItsRevision()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        await tree.FileInfoAsync("db.bin");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        await ClockTickAsync();
        mapped.Write('B');
        var moved = await tree.FileInfoAsync("db.bin");

        await ClockTickAsync();
        mapped.Write('C');

        Assert.NotEqual(moved.RevisionId, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>A file seen for the first time waits past the stamp its baseline stores.</summary>
    [Fact]
    public async Task AFileFirstSeenWaitsPastTheStamp()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        var waited = 0;
        tree.Client.Content.WaitPastStamp = _ => waited++;

        await tree.FileInfoAsync("db.bin");

        Assert.Equal(1, waited);
    }

    /// <summary>A file seen with a new size waits past the stamp its new baseline stores.</summary>
    [Fact]
    public async Task AFileSeenWithANewSizeWaitsPastTheStamp()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        await tree.FileInfoAsync("db.bin");
        await ClockTickAsync();
        tree.Write("db.bin", "AAAAA");
        var waited = 0;
        tree.Client.Content.WaitPastStamp = _ => waited++;

        await tree.FileInfoAsync("db.bin");

        Assert.Equal(1, waited);
    }

    /// <summary>A held file found identical to its remote twin takes that twin's digest as its baseline.</summary>
    [Fact]
    public async Task AWriteAfterAFileIsAdoptedMovesItsRevision()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        tree.Client.Adoption.Hold("db.bin");
        var checksum = VerifiedSha1(Bytes);
        NodeInfo<long> adopted;
        await using (var revision = await tree.Client.CreateFileAsync(FileAt("db.bin").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Bytes), checksum, Cancel);
            adopted = await revision.FinishAsync(checksum, Cancel);
        }

        await ClockTickAsync();
        mapped.Write('C');

        Assert.NotEqual(adopted.RevisionId, (await tree.FileInfoAsync("db.bin")).RevisionId);
    }

    /// <summary>
    /// A download that would replace the file must see a write made while it ran, or the write goes with the old file. The
    /// watcher reports the first write, so no baseline is settled and the revision's own write-back is the one that cleans
    /// the page.
    /// </summary>
    [Fact]
    public async Task ARevisionRefusesAFileWrittenThroughAMappingWhileItsDownloadRan()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        var original = tree.Client.ReadEntry(string.Empty, tree.RootId, "db.bin", written: true).Info!;

        await using (var revision = await tree.Client.CreateRevisionAsync(original, Bytes.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Bytes), FileContentChecksum.Empty, Cancel);
            await ClockTickAsync();
            mapped.Write('C');

            Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => revision.FinishAsync(FileContentChecksum.Empty, Cancel)));
        }

        Assert.Equal("CAAA", await File.ReadAllTextAsync(tree.Full("db.bin"), Cancel));
    }

    /// <summary>The call's effect on its own, through a descriptor that may only read: the page is cleaned and the next write stamped.</summary>
    [Fact]
    public async Task WritingAFileBackThroughAReadOnlyHandleLeavesTheNextMappedWriteStamped()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        using var handle = File.OpenHandle(tree.Full("db.bin"));
        Native.Linux.WriteBack(handle);
        var before = Native.Linux.Stat(handle).Version;

        await ClockTickAsync();
        Assert.Equal(before, Native.Linux.Stat(handle).Version);
        mapped.Write('C');

        Assert.NotEqual(before, Native.Linux.Stat(handle).Version);
    }

    /// <summary>
    /// A write landing between a held file's status read and its write-back is on a page that write-back cleans, so the next
    /// write is stamped. Written back before its status is read, that page would stay dirty and the next write would move
    /// no time. The write is placed there through the wait the reading makes after its status read.
    /// </summary>
    [Fact]
    public async Task AWriteBetweenAHeldFilesStatusAndItsWriteBackLeavesTheNextWriteStamped()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var mapped = Mapped.Of(tree.Full("db.bin"));
        mapped.Write('B');
        tree.Client.Adoption.Hold("db.bin");
        var waited = 0;
        tree.Client.Content.WaitPastStamp = _ =>
        {
            waited++;
            mapped.Write('B');
        };
        var checksum = VerifiedSha1(Bytes);
        await using (var revision = await tree.Client.CreateFileAsync(FileAt("db.bin").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Bytes), checksum, Cancel);
            await revision.FinishAsync(checksum, Cancel);
        }

        using var handle = File.OpenHandle(tree.Full("db.bin"));
        var adopted = Native.Linux.Stat(handle).Version;
        await ClockTickAsync();
        mapped.Write('C');

        Assert.Equal(1, waited);
        Assert.NotEqual(adopted, Native.Linux.Stat(handle).Version);
    }

    /// <summary>A file read for its upload waits past the stamp its bytes will be compared with.</summary>
    [Fact]
    public async Task AReadForAnUploadWaitsPastTheStamp()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        var read = await tree.FileInfoAsync("db.bin");
        var waited = 0;
        tree.Client.Content.WaitPastStamp = _ => waited++;

        await using (await tree.Client.OpenFileForReadingAsync(read, Cancel))
        {
            Assert.Equal(1, waited);
        }
    }

    /// <summary>A file read to compare its content waits past the stamp it is compared with.</summary>
    [Fact]
    public async Task AReadToCompareContentWaitsPastTheStamp()
    {
        using var tree = new TestTree();
        var pinned = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        tree.Write("db.bin", "AAAA");
        File.SetLastWriteTimeUtc(tree.Full("db.bin"), pinned);
        await tree.FileInfoAsync("db.bin");
        await ClockTickAsync();
        File.SetLastWriteTimeUtc(tree.Full("db.bin"), pinned);
        var waited = 0;
        tree.Client.Content.WaitPastStamp = _ => waited++;

        await tree.FileInfoAsync("db.bin");

        Assert.Equal(1, waited);
    }

    /// <summary>Two jiffies at the lowest clock rate a kernel is built with cover a coarse stamp, and an inode holding whole seconds needs a whole second.</summary>
    [Fact]
    public void AStampSettlesAfterTwoJiffiesOrAWholeSecond()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(20), Native.Linux.StampSettlesAfter(1));
        Assert.Equal(TimeSpan.FromMilliseconds(1100), Native.Linux.StampSettlesAfter(0));
    }

    /// <summary>The wait ends once the stamp is old enough that any later write reads differently from it.</summary>
    [Fact]
    public void WaitingPastAStampEndsOnceItHasSettled()
    {
        using var tree = new TestTree();
        tree.Write("db.bin", "AAAA");
        using var handle = File.OpenHandle(tree.Full("db.bin"));
        var stat = Native.Linux.Stat(handle);

        Native.Linux.WaitPastStamp(stat);

        Assert.True(DateTime.UtcNow >= stat.ChangedUtc + Native.Linux.StampSettlesAfter(stat.ChangedNanoseconds));
    }
}
