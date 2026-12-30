using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The recovery area is read, emptied and discarded only beneath the verified root's handle, so a link placed in it is
/// never followed out of the root.
/// </summary>
public sealed class RecoveryAreaTests
{
    [Fact]
    public async Task DiscardNeverFollowsALinkInPlaceOfTheArea()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "a.txt", "kept");
        var outside = PlantOutside(tree, id);

        Directory.Move(tree.Full(RecoveryArea.FolderName), tree.Full(".moved-area"));
        File.CreateSymbolicLink(tree.Full(RecoveryArea.FolderName), outside);

        Assert.Equal("unknown_entry", Assert.Throws<RecoveryActionException>(() => tree.Client.Recoveries.Discard(id, "a.txt")).Code);
        Assert.Equal("victim", File.ReadAllText(Path.Combine(outside, "Recovery", id, "a.txt")));
        Assert.Empty(tree.Client.Recoveries.Entries());
    }

    [Fact]
    public async Task ListingNeverReadsAnEntryThatIsALink()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "a.txt", "kept");
        var outside = PlantOutside(tree, "20990101T000000Z-00000000");
        File.CreateSymbolicLink(tree.Full($"{RecoveryArea.FolderName}/Recovery/20990101T000000Z-00000000"), Path.Combine(outside, "Recovery", "20990101T000000Z-00000000"));

        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        Assert.Equal(id, entry.Id);
        Assert.Equal("unknown_entry", Assert.Throws<RecoveryActionException>(() => tree.Client.Recoveries.Discard("20990101T000000Z-00000000", "a.txt")).Code);
        Assert.Equal("victim", File.ReadAllText(Path.Combine(outside, "Recovery", "20990101T000000Z-00000000", "a.txt")));
    }

    [Fact]
    public async Task DiscardRemovesALinkInsideAnEntryAsTheLink()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "kept");
        var directory = await tree.DirectoryInfoAsync("d");
        await tree.Client.DeleteAsync(directory, Cancel);
        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        var outside = Directory.CreateDirectory(Path.Combine(tree.Container, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "victim");
        File.CreateSymbolicLink(tree.Full($"{entry.ObjectPath}/link"), outside);

        tree.Client.Recoveries.Discard(entry.Id, "d");

        Assert.Empty(tree.Client.Recoveries.Entries());
        Assert.False(Directory.Exists(tree.Full($"{RecoveryArea.FolderName}/Recovery/{entry.Id}")));
        Assert.Equal("victim", File.ReadAllText(Path.Combine(outside, "victim.txt")));
    }

    [Fact]
    public async Task RestoreEmptiesItsEntryBeneathTheRoot()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "a.txt", "kept");

        Assert.Equal("b.txt", tree.Client.Recoveries.Restore(id, "b.txt"));

        Assert.Equal("kept", File.ReadAllText(tree.Full("b.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(tree.Full($"{RecoveryArea.FolderName}/Recovery")));
    }

    /// <summary>A manifest that names no original path is no entry, and leaves every other entry listed.</summary>
    [Fact]
    public async Task AManifestNamingNoOriginalPathIsLeftOutOfTheListing()
    {
        using var tree = new TestTree();
        var damaged = await PreserveAsync(tree, "a.txt", "kept");
        var manifest = tree.Full($"{RecoveryArea.FolderName}/Recovery/{damaged}.manifest.json");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest, Cancel)).Replace("\"a.txt\"", "null", StringComparison.Ordinal), Cancel);
        tree.Write("b.txt", "kept too");
        tree.Client.Preserve("b.txt", RecoveryReason.EngineDeletion);

        var entry = Assert.Single(tree.Client.Recoveries.Entries());

        Assert.Equal("b.txt", entry.Manifest.OriginalPath);
    }

    [Fact]
    public async Task ManifestIsPublishedWholeBesideAnEntryHoldingOnlyItsObject()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "a.txt", "kept");

        var inside = Directory.GetFileSystemEntries(tree.Full($"{RecoveryArea.FolderName}/Recovery/{id}")).Select(Path.GetFileName);
        Assert.Equal(["a.txt"], inside);
        var area = Directory.GetFileSystemEntries(tree.Full($"{RecoveryArea.FolderName}/Recovery")).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal([id, $"{id}.manifest.json"], area);
        Assert.Equal("a.txt", tree.Client.Recoveries.Entries().Single().Manifest.OriginalPath);
    }

    /// <summary>
    /// A file or a folder named manifest.json is kept like any other object: its own bytes are the entry's object, the
    /// listing names them, and restoring it returns exactly those bytes.
    /// </summary>
    [Fact]
    public async Task AnObjectNamedManifestIsKeptWithItsOwnBytes()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "manifest.json", "payload");

        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        Assert.Equal((id, "manifest.json"), (entry.Id, entry.Manifest.OriginalPath));
        Assert.Equal("payload", File.ReadAllText(tree.Full(entry.ObjectPath)));
        Assert.False(File.Exists(tree.Full("manifest.json")));
        Assert.Equal("manifest.json", tree.Client.Recoveries.Restore(id, "manifest.json"));
        Assert.Equal("payload", File.ReadAllText(tree.Full("manifest.json")));
        Assert.Empty(tree.Client.Recoveries.Entries());

        tree.Write("d/manifest.json/inner.txt", "inside");
        await tree.Client.DeleteAsync(await tree.DirectoryInfoAsync("d/manifest.json"), Cancel);
        var folder = Assert.Single(tree.Client.Recoveries.Entries());
        Assert.True(folder.Manifest.IsDirectory);
        Assert.Equal("inside", File.ReadAllText(tree.Full($"{folder.ObjectPath}/inner.txt")));
    }

    /// <summary>
    /// An entry written with its manifest inside its directory is still read, and one whose manifest names an object
    /// called manifest.json holds no object, so it is no entry and never shows its manifest as kept bytes.
    /// </summary>
    [Fact]
    public void EntriesWithTheManifestInsideAreReadAndAPhantomIsNot()
    {
        using var tree = new TestTree();
        var area = Directory.CreateDirectory(tree.Full($"{RecoveryArea.FolderName}/Recovery")).FullName;
        var earlier = Directory.CreateDirectory(Path.Combine(area, "20261030T000000Z-00000001")).FullName;
        File.WriteAllText(Path.Combine(earlier, "a.txt"), "kept");
        File.WriteAllText(Path.Combine(earlier, "manifest.json"), Manifest("a.txt"));
        var phantom = Directory.CreateDirectory(Path.Combine(area, "20261030T000000Z-00000002")).FullName;
        File.WriteAllText(Path.Combine(phantom, "manifest.json"), Manifest("manifest.json"));

        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        Assert.Equal("20261030T000000Z-00000001", entry.Id);
        tree.Client.Recoveries.Discard(entry.Id, "a.txt");
        Assert.False(Directory.Exists(earlier));

        static string Manifest(string name) =>
            $$"""{"OriginalPath":"{{name}}","Identity":1,"IsDirectory":false,"Size":4,"LastWriteTimeUtc":"2026-10-30T00:00:00Z","RecoveredAtUtc":"2026-10-30T00:00:00Z","Reason":0}""";
    }

    /// <summary>
    /// A reclaim interrupted by a stop leaves its entry under the holding name, which no listing reads; putting it back
    /// returns the entry whole under its own name.
    /// </summary>
    [Fact]
    public async Task AnInterruptedReclaimIsPutBack()
    {
        using var tree = new TestTree();
        var id = await PreserveAsync(tree, "a.txt", "kept");
        Directory.Move(tree.Full($"{RecoveryArea.FolderName}/Recovery/{id}"), tree.Full($"{RecoveryArea.FolderName}/Recovery/.reclaiming.{id}"));
        Assert.Empty(tree.Client.Recoveries.Entries());

        tree.Client.Recoveries.RestoreInterruptedReclaims();

        Assert.Equal("kept", File.ReadAllText(tree.Full(Assert.Single(tree.Client.Recoveries.Entries()).ObjectPath)));
    }

    /// <summary>
    /// A reclaim removes a kept file only when it is exactly as proved and open nowhere; a file open in a writer, a file
    /// changed since, and a link beside a proved file each stop it with the entry left whole under its own name.
    /// </summary>
    [Fact]
    public async Task AReclaimRemovesOnlyFilesExactlyAsProvedAndOpenNowhere()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "kept");
        await tree.Client.DeleteAsync(await tree.DirectoryInfoAsync("d"), Cancel);
        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        var proved = tree.Client.Recoveries.Files(entry.Id);
        var kept = tree.Full($"{entry.ObjectPath}/f.txt");

        await using (new FileStream(kept, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.Equal("in_use", tree.Client.Recoveries.Reclaim(entry.Id, "d", proved).Stopped?.Code);
        }

        File.AppendAllText(kept, "!");
        Assert.Equal("changed_since_proof", tree.Client.Recoveries.Reclaim(entry.Id, "d", proved).Stopped?.Code);
        Assert.Equal("kept!", File.ReadAllText(kept));

        var reproved = tree.Client.Recoveries.Files(entry.Id);
        File.CreateSymbolicLink(tree.Full($"{entry.ObjectPath}/link"), "/etc/hostname");
        var (_, linked) = tree.Client.Recoveries.Reclaim(entry.Id, "d", reproved);
        Assert.Equal("not_proved", linked?.Code);
        Assert.Single(tree.Client.Recoveries.Entries());

        File.Delete(tree.Full($"{entry.ObjectPath}/link"));
        var (removed, stopped) = tree.Client.Recoveries.Reclaim(entry.Id, "d", reproved);
        Assert.Null(stopped);
        Assert.Equal([reproved.Single().ObjectId], removed);
        Assert.Empty(tree.Client.Recoveries.Entries());
        Assert.Empty(Directory.GetFileSystemEntries(tree.Full($"{RecoveryArea.FolderName}/Recovery")));
    }

    /// <summary>
    /// Every walk of a tree counts from the object it starts at and stops at the same bound, because each level it enters
    /// holds a descriptor that every root shares: an object exactly as deep as the bound is described, sized, kept,
    /// exported and discarded, and one level deeper is refused before the destination or the entry changes.
    /// </summary>
    [Fact]
    public async Task WalksTakeAnObjectAtTheirBoundAndRefuseOneLevelDeeperWhole()
    {
        using var tree = new TestTree();
        var chain = Chain(RecoveryArea.MaxWalkDepth);
        tree.Write($"{chain}/f.txt", "deep");
        Assert.Single(tree.Client.DescribeFiles("d"));

        await tree.Client.DeleteAsync(await tree.DirectoryInfoAsync("d"), Cancel);
        var entry = Assert.Single(tree.Client.Recoveries.Entries());
        var first = Directory.CreateDirectory(Path.Combine(tree.Container, "export-first")).FullName;
        Assert.Equal(1, tree.Client.Recoveries.Export(entry.Id, first, [tree.RootPath]).Files);

        var kept = tree.Full($"{entry.ObjectPath}{chain[1..]}");
        Directory.CreateDirectory(Path.Combine(kept, "n"));
        var second = Directory.CreateDirectory(Path.Combine(tree.Container, "export-second")).FullName;
        Assert.Equal("too_deep", Assert.Throws<RecoveryActionException>(() => tree.Client.Recoveries.Export(entry.Id, second, [tree.RootPath])).Code);
        Assert.Empty(Directory.GetFileSystemEntries(second));
        Assert.Equal("too_deep", Assert.Throws<RecoveryActionException>(() => tree.Client.Recoveries.Discard(entry.Id, "d")).Code);
        Assert.Equal("deep", File.ReadAllText(Path.Combine(kept, "f.txt")));
        Assert.Equal(entry.Id, Assert.Single(tree.Client.Recoveries.Entries()).Id);

        Directory.Delete(Path.Combine(kept, "n"));
        tree.Client.Recoveries.Discard(entry.Id, "d");
        Assert.Empty(tree.Client.Recoveries.Entries());
    }

    /// <summary>A live tree one level deeper than the bound is neither described nor moved into the recovery area.</summary>
    [Fact]
    public async Task ALiveTreeDeeperThanTheBoundIsRefusedBeforeAnythingMoves()
    {
        using var tree = new TestTree();
        var chain = Chain(RecoveryArea.MaxWalkDepth + 1);
        tree.Write($"{chain}/f.txt", "deep");

        var described = Assert.Throws<FileSystemClientException<long>>(() => tree.Client.DescribeFiles("d"));
        Assert.Equal(FileSystemErrorCode.LocalStorageError, described.ErrorCode);
        Assert.Contains($"nested more than {RecoveryArea.MaxWalkDepth} folders", described.Message, StringComparison.Ordinal);
        var directory = await tree.DirectoryInfoAsync("d");
        var deletion = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => tree.Client.DeleteAsync(directory, Cancel));
        Assert.Equal(FileSystemErrorCode.LocalStorageError, deletion.ErrorCode);

        Assert.Equal("deep", File.ReadAllText(tree.Full($"{chain}/f.txt")));
        Assert.Empty(tree.Client.Recoveries.Entries());
    }

    /// <summary>The relative path of a chain of <paramref name="levels"/> directories starting at d.</summary>
    private static string Chain(int levels) => string.Join('/', ["d", .. Enumerable.Repeat("n", levels - 1)]);

    private static async Task<string> PreserveAsync(TestTree tree, string relativePath, string content)
    {
        tree.Write(relativePath, content);
        await tree.Client.DeleteAsync(await tree.FileInfoAsync(relativePath), Cancel);
        return Assert.Single(tree.Client.Recoveries.Entries()).Id;
    }

    /// <summary>A copy of an area outside the root holding an entry with the given identity and a file named a.txt.</summary>
    private static string PlantOutside(TestTree tree, string id)
    {
        var outside = Path.Combine(tree.Container, "outside-area");
        var entry = Directory.CreateDirectory(Path.Combine(outside, "Recovery", id)).FullName;
        File.WriteAllText(Path.Combine(entry, "a.txt"), "victim");
        File.WriteAllText(Path.Combine(entry, "manifest.json"), """{"OriginalPath":"a.txt","Identity":1,"IsDirectory":false,"Size":6,"LastWriteTimeUtc":"2026-01-01T00:00:00Z","RecoveredAtUtc":"2026-01-01T00:00:00Z","Reason":0}""");
        return outside;
    }
}

/// <summary>A write lease broken by another program, which the test starts.</summary>
[Collection(nameof(ProcessLimits))]
public sealed class LeaseBreakTests
{
    /// <summary>
    /// Another process opening a file under a write lease breaks the lease: the open waits until the lease is released,
    /// the break is announced with a signal that is ignored, so this process carries on, and a broken lease reads as not
    /// held, so a reclaim checking it would stop.
    /// </summary>
    [Fact]
    public async Task ALeaseBreakLeavesTheProcessRunningAndReadsAsNotHeld()
    {
        using var tree = new TestTree();
        tree.Write("leased.txt", "kept");
        using var file = File.OpenHandle(tree.Full("leased.txt"), FileMode.Open, FileAccess.Read);
        Assert.True(Native.Linux.TryWriteLease(file));
        Assert.True(Native.Linux.HoldsWriteLease(file));

        using var reader = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/cat", tree.Full("leased.txt")) { RedirectStandardOutput = true })!;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Native.Linux.HoldsWriteLease(file) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Cancel);
        }

        Assert.False(Native.Linux.HoldsWriteLease(file));
        Assert.False(reader.HasExited);
        Native.Linux.ReleaseLease(file);
        Assert.Equal("kept", await reader.StandardOutput.ReadToEndAsync(Cancel));
        await reader.WaitForExitAsync(Cancel);
        Assert.Equal(0, reader.ExitCode);
    }
}
