using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DriveLinux.Local.Native;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

public sealed class CoverageTests
{
    /// <summary>
    /// An entry whose open is refused holds its directory as unreadable while no rule excludes it; once the root's rules
    /// exclude it as what it is, the directory lists without it and without a gap, and a rule that names it only as a
    /// file leaves the folder holding its directory.
    /// </summary>
    [Fact]
    public async Task AnEntryThatCannotBeOpenedHoldsItsDirectoryUnlessTheRulesExcludeIt()
    {
        using var tree = new TestTree();
        tree.Write("d/keep.txt", "keep");
        Directory.CreateDirectory(tree.Full("d/locked"));
        var directory = await tree.DirectoryInfoAsync("d");
        tree.Client.RefusedOpen = path => path == "d/locked" ? Linux.EACCES : null;

        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, await FailureOf(() => tree.ListAsync(directory)));
        Assert.Contains(tree.Coverage.Gaps, gap => gap is { RelativePath: "d/locked", Kind: CoverageGapKind.Unreadable });

        tree.Client.Excluded = (path, isDirectory) => path == "d/locked" && !isDirectory;
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, await FailureOf(() => tree.ListAsync(directory)));

        tree.Client.Excluded = (path, isDirectory) => path == "d/locked" && isDirectory;
        Assert.Equal(["keep.txt"], (await tree.ListAsync(directory)).Select(child => child.Name));
        Assert.DoesNotContain(tree.Coverage.Gaps, gap => gap.RelativePath == "d/locked");
    }

    private static readonly string[] BothLinkNames = ["h/x.txt", "h/y.txt"];

    private static readonly string[] EveryNameListed =
        [".tmp.driveupload", ".~e-Temp-ab12cd.tmp", ".~lock.d.odt#", "ProtonDriveTemp", "a.tmp", "b.PART", "folder.tmp", "keep.txt", "protondrivebackup", "sub", "x.tmpx", "~$c.docx"];

    [Fact]
    public async Task NestedMountKeepsItsParentUnchangedAndReturnsWithTheSameIdentity()
    {
        using var tree = new TestTree();
        tree.Write("a/sub/kept.txt", "kept");
        tree.Write("a/other.txt", "other");
        var parent = await tree.DirectoryInfoAsync("a");
        var before = await tree.ListAsync(parent);
        var sub = Assert.Single(before, child => child.Name == "sub");
        var kept = Assert.Single(await tree.ListAsync(sub));

        Os.MountTmpfs(tree.Full("a/sub"));
        try
        {
            Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.ListAsync(parent)));
            Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.ListAsync(sub)));
            Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.FileInfoAsync("a/sub/kept.txt")));
            Assert.Equal(
                FileSystemErrorCode.LocalStorageError,
                await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt("a/sub/new").WithParentId(sub.Id), Cancel)));
            Assert.Contains(tree.Coverage.Gaps, gap => gap is { RelativePath: "a/sub", Kind: CoverageGapKind.MountBoundary });
        }
        finally
        {
            Os.Unmount(tree.Full("a/sub"));
        }

        var after = await tree.ListAsync(parent);
        Assert.Equal(before.Select(child => (child.Id, child.Name)).Order(), after.Select(child => (child.Id, child.Name)).Order());
        Assert.Equal(kept.Id, Assert.Single(await tree.ListAsync(sub)).Id);
        Assert.Empty(tree.Coverage.Gaps);
    }

    [Fact]
    public async Task HardLinkedFileKeepsItsDirectoryUnchangedUntilTheLinkIsGone()
    {
        using var tree = new TestTree();
        tree.Write("h/x.txt", "linked");
        var directory = await tree.DirectoryInfoAsync("h");
        Os.HardLink(tree.Full("h/x.txt"), tree.Full("h/y.txt"));

        Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.ListAsync(directory)));
        Assert.Equal(
            BothLinkNames,
            tree.Coverage.Gaps.Where(gap => gap.Kind == CoverageGapKind.HardLink).Select(gap => gap.RelativePath));

        File.Delete(tree.Full("h/y.txt"));
        Assert.Equal("x.txt", Assert.Single(await tree.ListAsync(directory)).Name);
        Assert.Empty(tree.Coverage.Gaps);
    }

    [Fact]
    public async Task NameThatIsNotUtf8KeepsItsDirectoryUnchanged()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full("n"));
        tree.Write("n/fine.txt", "x");
        var directory = await tree.DirectoryInfoAsync("n");
        Os.FileWithRawName(tree.Full("n"), [0x66, 0xFF, 0x2E, 0x74]);

        Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.ListAsync(directory)));
        Assert.Contains(tree.Coverage.Gaps, gap => gap.Kind == CoverageGapKind.InvalidName);
    }

    [Fact]
    public async Task NamesDifferingOnlyInCaseHoldTheirDirectory()
    {
        using var tree = new TestTree();
        tree.Write("c/Notes.md", "one");
        tree.Write("c/notes.md", "two");
        tree.Write("c/other.txt", "three");
        var directory = await tree.DirectoryInfoAsync("c");

        Assert.Equal(FileSystemErrorCode.LocalStorageError, await FailureOf(() => tree.ListAsync(directory)));
        Assert.Equal(2, tree.Coverage.Gaps.Count(gap => gap.Kind == CoverageGapKind.CaseCollision));

        File.Delete(tree.Full("c/notes.md"));
        Assert.Equal(2, (await tree.ListAsync(directory)).Count);
        Assert.Empty(tree.Coverage.Gaps);
    }

    [Fact]
    public async Task SymlinksAndPipesAreLeftOutAndReported()
    {
        using var tree = new TestTree();
        tree.Write("s/real.txt", "real");
        File.CreateSymbolicLink(tree.Full("s/link"), "real.txt");
        Os.Fifo(tree.Full("s/pipe"));
        var directory = await tree.DirectoryInfoAsync("s");

        var children = await tree.ListAsync(directory);

        Assert.Equal("real.txt", Assert.Single(children).Name);
        Assert.Equal(
            new[] { ("s/link", CoverageGapKind.UnsupportedObject), ("s/pipe", CoverageGapKind.UnsupportedObject) },
            tree.Coverage.Gaps.Select(gap => (gap.RelativePath, gap.Kind)));
        Assert.Equal(FileSystemErrorCode.PathNotFound, await FailureOf(() => tree.FileInfoAsync("s/link")));
    }

    /// <summary>
    /// Names Proton's engine never synchronises are reported where they stand and still listed, since the engine keeps
    /// them out itself: its own folder names at the top of the root only, and the temporary names of other programs at
    /// any depth, while the client's own download names and names that only resemble them are not reported.
    /// </summary>
    [Fact]
    public async Task NamesTheEngineIgnoresAreListedAndReported()
    {
        using var tree = new TestTree();
        tree.Client.ReservedTopLevelNames = ["ProtonDriveTemp", "ProtonDriveBackup"];
        Directory.CreateDirectory(tree.Full("ProtonDriveTemp"));
        tree.Write("protondrivebackup", "file named like the backup folder");
        tree.Write("a.tmp", "a");
        tree.Write("b.PART", "b");
        tree.Write("~$c.docx", "c");
        tree.Write(".~lock.d.odt#", "d");
        Directory.CreateDirectory(tree.Full(".tmp.driveupload"));
        tree.Write(".~e-Temp-ab12cd.tmp", "the client's own download");
        tree.Write("keep.txt", "kept");
        tree.Write("x.tmpx", "x");
        Directory.CreateDirectory(tree.Full("folder.tmp"));
        tree.Write("sub/ProtonDriveTemp/inner.txt", "nested");
        tree.Write("sub/f.download", "f");

        var listed = await tree.ListAsync(tree.RootNode);
        var sub = await tree.DirectoryInfoAsync("sub");
        await tree.ListAsync(sub);

        Assert.Equal(EveryNameListed, listed.Select(child => child.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[]
            {
                (".tmp.driveupload", CoverageGapKind.TemporaryName),
                (".~lock.d.odt#", CoverageGapKind.TemporaryName),
                ("ProtonDriveTemp", CoverageGapKind.ReservedName),
                ("a.tmp", CoverageGapKind.TemporaryName),
                ("b.PART", CoverageGapKind.TemporaryName),
                ("protondrivebackup", CoverageGapKind.ReservedName),
                ("sub/f.download", CoverageGapKind.TemporaryName),
                ("~$c.docx", CoverageGapKind.TemporaryName),
            },
            tree.Coverage.Gaps.OrderBy(gap => gap.RelativePath, StringComparer.Ordinal).Select(gap => (gap.RelativePath, gap.Kind)));
    }

    [Fact]
    public async Task RecoveryAreaIsNeverListed()
    {
        using var tree = new TestTree();
        tree.Write("gone.txt", "x");
        tree.Write("stays.txt", "y");
        await tree.Client.DeleteAsync(await tree.FileInfoAsync("gone.txt"), Cancel);

        Assert.True(Directory.Exists(tree.Full(RecoveryArea.FolderName)));
        Assert.Equal("stays.txt", Assert.Single(await tree.ListAsync(tree.RootNode)).Name);
        Assert.Equal(
            FileSystemErrorCode.InvalidName,
            await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt(RecoveryArea.FolderName).WithParentId(tree.RootId), Cancel)));
    }
}

public sealed class ConfinementTests
{
    private static readonly string[] OnlyTheOriginalFile = ["f.txt"];

    [Fact]
    public async Task DirectoryReplacedBySymlinkLeadsNowhere()
    {
        using var tree = new TestTree();
        tree.Write("d/f.txt", "inside");
        var file = await tree.FileInfoAsync("d/f.txt");
        var directory = await tree.DirectoryInfoAsync("d");
        var outside = Path.Combine(tree.Container, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "f.txt"), "outside");
        Directory.Move(tree.Full("d"), tree.Full("d-real"));
        File.CreateSymbolicLink(tree.Full("d"), outside);

        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.Client.GetInfoAsync(FileAt("d/f.txt").WithId(file.Id), Cancel)));
        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.Client.OpenFileForReadingAsync(file, Cancel)));
        Assert.Equal(
            FileSystemErrorCode.DirectoryNotFound,
            await FailureOf(() => tree.Client.CreateFileAsync(FileAt("d/new.txt").WithParentId(directory.Id), null, null!, null!, null, Cancel)));
        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.Client.DeleteAsync(file, Cancel)));
        Assert.Equal(OnlyTheOriginalFile, Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "f.txt")));
    }

    [Fact]
    public async Task PathsWithDotElementsAreRefused()
    {
        using var tree = new TestTree();

        Assert.Equal(FileSystemErrorCode.InvalidName, await FailureOf(() => tree.FileInfoAsync("../escape.txt")));
        Assert.Equal(FileSystemErrorCode.InvalidName, await FailureOf(() => tree.FileInfoAsync("a/./b.txt")));
        Assert.Equal(FileSystemErrorCode.InvalidName, await FailureOf(() => tree.FileInfoAsync("/absolute.txt")));
    }
}
