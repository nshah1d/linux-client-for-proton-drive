using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// A file with several names is given to the engine as a file at each of them: every name has an identity of its own, all
/// share what is known of the content, and a link made or removed changes neither what a request finds nor what the engine
/// is told of the content.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class HardLinkTests
{
    private static readonly DateTime Pinned = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task EachNameIsListedWithAnIdentityThatLastsWhileTheNameDoes()
    {
        using var tree = new TestTree();
        tree.Write("h/x.txt", "linked");
        Directory.CreateDirectory(tree.Full("other"));
        var alone = (await tree.FileInfoAsync("h/x.txt")).Id;
        Os.HardLink(tree.Full("h/x.txt"), tree.Full("h/y.txt"));
        Os.HardLink(tree.Full("h/x.txt"), tree.Full("other/x.txt"));

        var first = await IdentitiesAsync(tree);
        Assert.Equal(["h/x.txt", "h/y.txt", "other/x.txt"], first.Keys);
        Assert.Equal(3, first.Values.Distinct().Count());
        Assert.DoesNotContain(alone, first.Values);
        Assert.Empty(tree.Coverage.Gaps);

        File.WriteAllText(tree.Full("h/x.txt"), "written through one name");
        Directory.Move(tree.Full("other"), tree.Full("moved"));
        var second = await IdentitiesAsync(tree);
        Assert.Equal(first["h/x.txt"], second["h/x.txt"]);
        Assert.Equal(first["h/y.txt"], second["h/y.txt"]);
        Assert.Equal(first["other/x.txt"], second["moved/x.txt"]);

        File.Delete(tree.Full("h/y.txt"));
        File.Delete(tree.Full("moved/x.txt"));
        Assert.Equal(alone, (await IdentitiesAsync(tree))["h/x.txt"]);
    }

    /// <summary>The identity of a name follows its written definition, computed here from the kernel's own numbers.</summary>
    [Fact]
    public async Task ANamesIdentityIsTheStartOfADigestOfItsFolderItsFileAndItself()
    {
        using var tree = new TestTree();
        tree.Write("h/naïve.txt", "linked");
        var directory = (await tree.DirectoryInfoAsync("h")).Id;
        var file = (await tree.FileInfoAsync("h/naïve.txt")).Id;
        Os.HardLink(tree.Full("h/naïve.txt"), tree.Full("second"));

        var numbers = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(numbers, directory);
        BinaryPrimitives.WriteInt64LittleEndian(numbers.AsSpan(8), file);
        byte[] input = [.. numbers, .. Encoding.UTF8.GetBytes("naïve.txt")];

        Assert.Equal(BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(input)), (await tree.FileInfoAsync("h/naïve.txt")).Id);
    }

    /// <summary>The longest name a directory holds, in one-byte and in three-byte characters, has an identity as any other.</summary>
    [Theory]
    [InlineData("n", 255)]
    [InlineData("山", 85)]
    public async Task TheLongestNamesHaveIdentities(string character, int length)
    {
        using var tree = new TestTree();
        var name = string.Concat(Enumerable.Repeat(character, length));
        tree.Write("f.txt", "linked");
        Os.HardLink(tree.Full("f.txt"), tree.Full(name));

        var identities = await IdentitiesAsync(tree);

        Assert.Equal(2, identities.Count);
        Assert.NotEqual(identities["f.txt"], identities[name]);
    }

    /// <summary>
    /// A request naming the file by the identity it had before a link was made, or before the last other name went, finds
    /// it and answers under the identity it was asked for; the identity of another of its names finds nothing here.
    /// </summary>
    [Fact]
    public async Task AnIdentityFromBeforeALinkWasMadeOrRemovedStillNamesTheFile()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "linked");
        var alone = (await tree.FileInfoAsync("a.txt")).Id;
        Os.HardLink(tree.Full("a.txt"), tree.Full("b.txt"));
        var named = await IdentitiesAsync(tree);

        Assert.Equal(alone, (await tree.Client.GetInfoAsync(FileAt("a.txt").WithId(alone), Cancel)).Id);
        Assert.Equal(named["a.txt"], (await tree.Client.GetInfoAsync(FileAt("a.txt").WithId(named["a.txt"]), Cancel)).Id);
        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.Client.GetInfoAsync(FileAt("a.txt").WithId(named["b.txt"]), Cancel)));

        File.Delete(tree.Full("b.txt"));
        Assert.Equal(named["a.txt"], (await tree.Client.GetInfoAsync(FileAt("a.txt").WithId(named["a.txt"]), Cancel)).Id);
    }

    /// <summary>
    /// A link made or removed moves the file's status change time and nothing else, so the content every name reports stays
    /// the content the engine uploaded, and nothing is sent again.
    /// </summary>
    [Fact]
    public async Task ALinkMadeOrRemovedLeavesTheContentAsItWas()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "linked");
        var uploaded = await UploadedRevisionAsync(tree, "a.txt");

        Os.HardLink(tree.Full("a.txt"), tree.Full("b.txt"));
        Assert.Equal([uploaded, uploaded], (await tree.ListAsync(tree.RootNode)).Select(child => child.RevisionId));

        Os.HardLink(tree.Full("a.txt"), tree.Full("c.txt"));
        File.Delete(tree.Full("b.txt"));
        Assert.Equal([uploaded, uploaded], (await tree.ListAsync(tree.RootNode)).Select(child => child.RevisionId));

        File.Delete(tree.Full("c.txt"));
        Assert.Equal(uploaded, Assert.Single(await tree.ListAsync(tree.RootNode)).RevisionId);
    }

    /// <summary>A change made through one name is a change at the other, though it keeps the size and modification time.</summary>
    [Fact]
    public async Task AChangeThroughOneNameIsAChangeAtTheOther()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "one");
        File.SetLastWriteTimeUtc(tree.Full("a.txt"), Pinned);
        Os.HardLink(tree.Full("a.txt"), tree.Full("b.txt"));
        var before = await UploadedRevisionAsync(tree, "b.txt");

        File.WriteAllText(tree.Full("a.txt"), "two");
        File.SetLastWriteTimeUtc(tree.Full("a.txt"), Pinned);
        await tree.FileInfoAsync("a.txt");

        Assert.NotEqual(before, (await tree.FileInfoAsync("b.txt")).RevisionId);
    }

    /// <summary>
    /// Content seen through one name alone at another time, and then replaced by a third content with the first one's size
    /// and time, is a change at the name that never saw what came between.
    /// </summary>
    [Fact]
    public async Task ContentPutBackThroughAnotherNameWithItsFirstTimeIsAChange()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "one");
        Os.HardLink(tree.Full("a.txt"), tree.Full("b.txt"));
        var before = await UploadedRevisionAsync(tree, "b.txt");
        var moment = Path.Combine(tree.Container, "moment");
        await File.WriteAllTextAsync(moment, string.Empty, Cancel);
        GiveTimeOf(tree.Full("a.txt"), moment);
        await tree.PastLastChangeAsync(tree.Full("a.txt"));

        File.WriteAllText(tree.Full("a.txt"), "two");
        await tree.FileInfoAsync("a.txt");
        File.WriteAllText(tree.Full("a.txt"), "six");
        GiveTimeOf(moment, tree.Full("a.txt"));

        Assert.NotEqual(before, (await tree.FileInfoAsync("b.txt")).RevisionId);
    }

    /// <summary>
    /// A request made for the content last described at one name is refused once other content stands there, though what was
    /// written through another name since then has the first one's size and modification time.
    /// </summary>
    [Fact]
    public async Task ARequestForContentReplacedThroughAnotherNameIsRefused()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "one");
        await UploadedRevisionAsync(tree, "a.txt");
        Os.HardLink(tree.Full("a.txt"), tree.Full("b.txt"));
        var described = await tree.FileInfoAsync("b.txt");
        var moment = Path.Combine(tree.Container, "moment");
        await File.WriteAllTextAsync(moment, string.Empty, Cancel);
        GiveTimeOf(tree.Full("a.txt"), moment);
        await tree.PastLastChangeAsync(tree.Full("a.txt"));
        File.WriteAllText(tree.Full("a.txt"), "two");
        await tree.FileInfoAsync("a.txt");

        File.WriteAllText(tree.Full("a.txt"), "six");
        GiveTimeOf(moment, tree.Full("a.txt"));

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => tree.Client.OpenFileForReadingAsync(described, Cancel)));
    }

    /// <summary>
    /// When links are made to an uploaded file, its status change time moves and its content is read once to show it is
    /// unchanged, however many names it then has, and a later listing reads nothing.
    /// </summary>
    [Fact]
    public async Task AFilesContentIsReadOnceWhateverTheNumberOfItsNames()
    {
        using var tree = new TestTree();
        var content = new string('c', 10_000);
        tree.Write("a.txt", content);
        await UploadedRevisionAsync(tree, "a.txt");
        for (var name = 0; name < 20; name++)
        {
            Directory.CreateDirectory(tree.Full($"d{name}"));
            Os.HardLink(tree.Full("a.txt"), tree.Full($"d{name}/a.txt"));
        }

        Assert.Equal(content.Length, await HashedByAListingOfAllAsync(tree));
        Assert.Equal(0, await HashedByAListingOfAllAsync(tree));
    }

    /// <summary>A second name reaches the engine as a file of its own, with no re-read of the root asked for.</summary>
    [Fact]
    public async Task ASecondNameIsReportedAsAFileOfItsOwn()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await WatchedAsync(tree);
        var batches = Collect(watcher);
        var uploaded = await UploadedRevisionAsync(tree, "a/f.txt");
        var known = (await tree.FileInfoAsync("a/f.txt")).Id;

        Os.HardLink(tree.Full("a/f.txt"), tree.Full("a/g.txt"));
        var entry = Assert.Single(await DrainAsync(watcher, batches));

        Assert.Equal((EventLogChangeType.ChangedOrMoved, "a/g.txt", uploaded), (entry.ChangeType, entry.Path, entry.RevisionId));
        Assert.NotEqual(known, entry.Id);
    }

    /// <summary>
    /// A name whose file has gained a second one is reported under its new identity at its next event, behind the old
    /// identity's departure, which the engine reads as the same file, with the content it held.
    /// </summary>
    [Fact]
    public async Task ANameWhoseFileGainedAnotherIsReportedAsTheSameFileUnderItsNewIdentity()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await WatchedAsync(tree);
        var batches = Collect(watcher);
        var revision = await UploadedRevisionAsync(tree, "a/f.txt");
        var alone = (await tree.FileInfoAsync("a/f.txt")).Id;

        Os.HardLink(tree.Full("a/f.txt"), Path.Combine(tree.Container, "outside.txt"));
        File.SetUnixFileMode(tree.Full("a/f.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Collection(
            await DrainAsync(watcher, batches),
            gone => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "a/f.txt", alone), (gone.ChangeType, gone.Path, gone.Id)),
            here => Assert.Equal((EventLogChangeType.ChangedOrMoved, "a/f.txt", revision), (here.ChangeType, here.Path, here.RevisionId)));
        Assert.NotNull(tree.Client.ContentBaselines.Find(alone));
    }

    /// <summary>
    /// The first name of a file goes in the same drain as its second is touched. The second, now the only one, takes the
    /// file's own identity, so the engine is told that the file moved there and that what stood there is gone.
    /// </summary>
    [Fact]
    public async Task TheLastNameLeftTakesTheFilesOwnIdentity()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        using var watcher = await WatchedAsync(tree);
        var batches = Collect(watcher);
        var alone = (await tree.FileInfoAsync("a/f.txt")).Id;
        Os.HardLink(tree.Full("a/f.txt"), tree.Full("a/g.txt"));
        var second = Assert.Single(await DrainAsync(watcher, batches)).Id;

        File.Delete(tree.Full("a/f.txt"));
        File.SetUnixFileMode(tree.Full("a/g.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Collection(
            await DrainAsync(watcher, batches),
            gone => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "a/g.txt", second), (gone.ChangeType, gone.Path, gone.Id)),
            here => Assert.Equal((EventLogChangeType.ChangedOrMoved, "a/g.txt", alone), (here.ChangeType, here.Path, here.Id)));
        Assert.NotNull(tree.Client.ContentBaselines.Find(alone));
    }

    /// <summary>
    /// A name the engine moves takes another identity at its new place, while the engine goes on holding the one it moved.
    /// The watcher reports that one away from both places before it reports the new one, so the engine reads one file.
    /// </summary>
    [Fact]
    public async Task ANameTheEngineMovedIsReportedAtItsNewPlaceBehindTheIdentityTheEngineHolds()
    {
        using var tree = new TestTree();
        tree.Write("a/f.txt", "f");
        Os.HardLink(tree.Full("a/f.txt"), tree.Full("a/g.txt"));
        using var watcher = await WatchedAsync(tree);
        var batches = Collect(watcher);
        await UploadedRevisionAsync(tree, "a/g.txt");
        var info = await tree.FileInfoAsync("a/g.txt");

        await tree.Client.MoveAsync(info, NodeInfo<long>.File().WithName("h.txt"), Cancel);
        var entries = await DrainAsync(watcher, batches);

        Assert.Collection(
            entries,
            left => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "a/g.txt", info.Id), (left.ChangeType, left.Path, left.Id)),
            gone => Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "a/h.txt", info.Id), (gone.ChangeType, gone.Path, gone.Id)),
            here => Assert.Equal((EventLogChangeType.ChangedOrMoved, "a/h.txt", info.RevisionId), (here.ChangeType, here.Path, here.RevisionId)));
    }

    /// <summary>
    /// A file held back until its remote twin is compared, and given another name meanwhile, takes the twin's digest under
    /// its own identity.
    /// </summary>
    [Fact]
    public async Task ALinkedFileIsAdoptedUnderItsOwnIdentity()
    {
        using var tree = new TestTree();
        var bytes = "same"u8.ToArray();
        tree.Write("f.txt", "same");
        Os.HardLink(tree.Full("f.txt"), Path.Combine(tree.Container, "outside.txt"));
        var own = Assert.Single(tree.Client.DescribeFiles("f.txt")).ObjectId;
        tree.Client.Adoption.Hold("f.txt");

        await using (var revision = await tree.Client.CreateFileAsync(FileAt("f.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(bytes), VerifiedSha1(bytes), Cancel);
            await revision.FinishAsync(VerifiedSha1(bytes), Cancel);
        }

        Assert.Equal(Sha1Of(bytes), tree.Client.ContentBaselines.Find(own)?.Sha1);
    }

    /// <summary>
    /// The files of a folder are described with the identity of each name and with their own, both the same whether a file
    /// has one name or several, so the engine can be asked for a file under either.
    /// </summary>
    [Fact]
    public async Task TheFilesOfAFolderKeepTheirNamesIdentitiesWhateverIsLinked()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "f");
        var alone = Assert.Single(tree.Client.DescribeFiles("d"));
        Os.HardLink(tree.Full("d/f.txt"), tree.Full("d/g.txt"));

        var linked = tree.Client.DescribeFiles("d");
        var identities = await IdentitiesAsync(tree);

        Assert.Equal(["d/f.txt", "d/g.txt"], linked.Select(file => file.RelativePath).Order(StringComparer.Ordinal));
        Assert.All(linked, file => Assert.Equal((identities[file.RelativePath], alone.ObjectId), (file.NameId, file.ObjectId)));
        Assert.Equal(identities["d/f.txt"], alone.NameId);
        Assert.NotEqual(identities["d/f.txt"], identities["d/g.txt"]);
    }

    /// <summary>A folder deleted by the engine takes both names of a file it held with it, and both are listed, proved and reclaimed.</summary>
    [Fact]
    public async Task AKeptFolderHoldingTwoNamesOfOneFileIsReclaimedWhole()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "kept");
        Os.HardLink(tree.Full("d/f.txt"), tree.Full("d/g.txt"));
        await tree.Client.DeleteAsync(await tree.DirectoryInfoAsync("d"), Cancel);
        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        var files = tree.Client.Recoveries.Files(entry.Id);

        Assert.Equal(["f.txt", "g.txt"], files.Select(file => Path.GetFileName(file.RelativePath)).Order(StringComparer.Ordinal));
        Assert.Single(files.Select(file => file.ObjectId).Distinct());
        Assert.Null(tree.Client.Recoveries.Reclaim(entry.Id, "d", files).Stopped);
        Assert.Empty(tree.Client.Recoveries.Entries());
    }

    /// <summary>Gives a file another's modification time to the nanosecond.</summary>
    private static void GiveTimeOf(string from, string to)
    {
        using var file = File.OpenHandle(from);
        var stat = DriveLinux.Local.Native.Linux.Stat(file);
        Os.SetModificationTime(to, stat.ModifiedSeconds, stat.ModifiedNanoseconds);
    }

    private static async Task<SortedDictionary<string, long>> IdentitiesAsync(TestTree tree) =>
        new((await DescribeAllAsync(tree)).ToDictionary(file => file.Path, file => file.Id), StringComparer.Ordinal);

    private static async Task<long> HashedByAListingOfAllAsync(TestTree tree)
    {
        var counters = new WorkCounters();
        using (WorkLedger.Attribute(counters))
        {
            await DescribeAllAsync(tree);
        }

        return counters[WorkKind.BytesHashed];
    }

    /// <summary>Lists the whole root as the engine does, and returns every file.</summary>
    private static async Task<List<NodeInfo<long>>> DescribeAllAsync(TestTree tree)
    {
        var files = new List<NodeInfo<long>>();
        var pending = new Stack<NodeInfo<long>>([tree.RootNode]);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in await tree.ListAsync(directory))
            {
                if (child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push(child);
                }
                else
                {
                    files.Add(child);
                }
            }
        }

        return files;
    }

    /// <summary>The revision a file has after the engine read its digest for an upload, as an upload records it.</summary>
    private static async Task<string?> UploadedRevisionAsync(TestTree tree, string relativePath)
    {
        var info = await tree.FileInfoAsync(relativePath);
        using var source = await tree.Client.OpenFileForReadingAsync(info, Cancel);
        await source.GetContentChecksumAsync(Cancel);
        return (await tree.FileInfoAsync(relativePath)).RevisionId;
    }

    /// <summary>A watcher whose first re-read has been asked for and made, so the next drain reports only what changes.</summary>
    private static async Task<InotifyEventLog> WatchedAsync(TestTree tree)
    {
        var watcher = new InotifyEventLog(tree.Client, volumeId: 1);
        watcher.Enable();
        await watcher.GetEventsAsync();
        await DescribeAllAsync(tree);
        return watcher;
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
}
