using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

public sealed class RootTests
{
    /// <summary>
    /// A path at which nothing exists, as a path outside the trees the service can reach appears to it, is refused as
    /// missing, never as a link.
    /// </summary>
    [Fact]
    public void ProbeRefusesAMissingPathAsMissing()
    {
        using var tree = new TestTree();

        var refusal = Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(tree.RootPath + "-missing"));

        Assert.Contains("doesn't exist", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("symlink", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeRefusesAPathThatIsNotAbsoluteAndCanonical()
    {
        using var tree = new TestTree();

        Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe("relative/root"));
        Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(tree.RootPath + "/"));
        Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(tree.RootPath + "/../root"));
    }

    [Fact]
    public void ProbeRefusesAPathThroughASymlink()
    {
        using var tree = new TestTree();
        var link = Path.Combine(tree.Container, "link");
        File.CreateSymbolicLink(link, tree.RootPath);

        Assert.Contains("symbolic link", Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(link)).Message, StringComparison.Ordinal);
    }

    /// <summary>A root on a read-only mount, as one outside the service's writable view appears to it, is refused.</summary>
    [Fact]
    public void ProbeRefusesARootTheProcessCannotWriteIn()
    {
        using var tree = new TestTree();
        var mountpoint = Path.Combine(tree.Container, "read-only");
        Directory.CreateDirectory(mountpoint);
        Os.BindMountReadOnly(tree.RootPath, mountpoint);
        try
        {
            Assert.Contains("read-only", Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(mountpoint)).Message, StringComparison.Ordinal);
            Assert.Equal(tree.RootId, LocalRootBinding.Probe(tree.RootPath).RootNodeId);
        }
        finally
        {
            Os.Unmount(mountpoint);
        }
    }

    [Fact]
    public void ProbeRefusesAFileSystemWithoutGenerationNumbers()
    {
        using var tree = new TestTree();
        var mountpoint = Path.Combine(tree.Container, "tmpfs");
        Directory.CreateDirectory(mountpoint);
        Os.MountTmpfs(mountpoint);
        try
        {
            var refusal = Assert.Throws<LocalRootException>(() => LocalRootBinding.Probe(mountpoint));
            Assert.Contains("can't reliably identify files", refusal.Message, StringComparison.Ordinal);
        }
        finally
        {
            Os.Unmount(mountpoint);
        }
    }

    /// <summary>
    /// The registered storage reached through a new mount is the same source, so the check reports a changed mount rather
    /// than changed storage, and every request is refused until the new mount is pinned.
    /// </summary>
    [Fact]
    public async Task NewMountOfTheSameStorageStopsWorkUntilItIsPinned()
    {
        using var tree = new TestTree();
        tree.Write("kept.txt", "kept");
        var first = tree.Client.PinMount();
        Assert.Equal(RootCheck.Verified, tree.Client.CheckRoot());

        Os.BindMount(tree.RootPath, tree.RootPath);
        try
        {
            Assert.Equal(RootCheck.MountChanged, tree.Client.CheckRoot());
            Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.ListAsync(tree.RootNode)));

            var second = tree.Client.PinMount();
            Assert.Equal(first.Device, second.Device);
            Assert.NotEqual(first.MountId, second.MountId);
            Assert.Equal(RootCheck.Verified, tree.Client.CheckRoot());
            Assert.Single(await tree.ListAsync(tree.RootNode));
        }
        finally
        {
            Os.Unmount(tree.RootPath);
        }

        Assert.Equal(RootCheck.MountChanged, tree.Client.CheckRoot());
    }

    /// <summary>A file opened for upload reports itself changed once the root's mount changes, so content read across the change is not committed.</summary>
    [Fact]
    public async Task FileReadAcrossAMountChangeReportsItselfChanged()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "content");
        tree.Client.PinMount();
        var file = Assert.Single(await tree.ListAsync(tree.RootNode));
        using var source = await tree.Client.OpenFileForReadingAsync(file, Cancel);
        Assert.True(source.TryGetFileHasChanged(out var before));
        Assert.False(before);

        Os.BindMount(tree.RootPath, tree.RootPath);
        try
        {
            Assert.True(source.TryGetFileHasChanged(out var after));
            Assert.True(after);
        }
        finally
        {
            Os.Unmount(tree.RootPath);
        }
    }

    /// <summary>A listing read while the root's mount changed fails whole, so none of it can be read as deletions.</summary>
    [Fact]
    public async Task ListingThatStraddlesAMountChangeFailsWhole()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "a");
        tree.Client.PinMount();
        var mounted = false;
        tree.Client.AfterListingRead = () =>
        {
            if (!mounted)
            {
                mounted = true;
                Os.BindMount(tree.RootPath, tree.RootPath);
            }
        };

        try
        {
            Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.ListAsync(tree.RootNode)));
            Assert.True(mounted);
        }
        finally
        {
            Os.Unmount(tree.RootPath);
        }
    }

    [Fact]
    public void MountPointEscapesAreDecoded()
    {
        Assert.Equal("/media/user/A Drive\\x", MountTable.Unescape("/media/user/A\\040Drive\\134x"));
        Assert.Equal("/mnt/my drive/😀", MountTable.Unescape("/mnt/my\\040drive/😀"));
    }

    [Fact]
    public async Task RootListingNamesTheRootAndItsChildren()
    {
        using var tree = new TestTree();
        tree.Write("a.txt", "hello");
        Directory.CreateDirectory(tree.Full("d"));

        var roots = await tree.ListAsync(NodeInfo<long>.Empty());
        var children = await tree.ListAsync(tree.RootNode);

        Assert.Equal(tree.RootId, Assert.Single(roots).Id);
        var file = Assert.Single(children, child => child.Name == "a.txt");
        var directory = Assert.Single(children, child => child.Name == "d");
        Assert.Equal(2, children.Count);
        Assert.Equal(5, file.Size);
        Assert.False(file.Attributes.HasFlag(FileAttributes.Directory));
        Assert.True(directory.Attributes.HasFlag(FileAttributes.Directory));
        Assert.All(children, child => Assert.Equal(tree.RootId, child.ParentId));
        Assert.NotEqual(file.Id, directory.Id);
        Assert.Equal(File.GetLastWriteTimeUtc(tree.Full("a.txt")), file.LastWriteTimeUtc);
    }

    [Fact]
    public async Task MissingRootIsReportedAndNothingIsRecreated()
    {
        using var tree = new TestTree();
        Directory.Move(tree.RootPath, tree.RootPath + "-moved");

        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.ListAsync(tree.RootNode)));
        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt("d").WithParentId(tree.RootId), Cancel)));
        Assert.False(Directory.Exists(tree.RootPath));
    }

    [Fact]
    public async Task ReplacedRootIsAnIdentityMismatch()
    {
        using var tree = new TestTree();
        Directory.Move(tree.RootPath, tree.RootPath + "-moved");
        tree.Write("foreign.txt", "not the registered storage");

        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.ListAsync(tree.RootNode)));
        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.FileInfoAsync("foreign.txt")));
    }

    [Fact]
    public async Task EmptyMountpointAtTheRootIsAnIdentityMismatchUntilTheStorageReturns()
    {
        using var tree = new TestTree();
        tree.Write("kept.txt", "kept");
        var before = await tree.ListAsync(tree.RootNode);

        Os.MountTmpfs(tree.RootPath);
        try
        {
            Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.ListAsync(tree.RootNode)));
            Assert.Equal(
                FileSystemErrorCode.IdentityMismatch,
                await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt("d").WithParentId(tree.RootId), Cancel)));
            Assert.Empty(Directory.GetFileSystemEntries(tree.RootPath));
        }
        finally
        {
            Os.Unmount(tree.RootPath);
        }

        var after = await tree.ListAsync(tree.RootNode);
        Assert.Equal(before.Select(child => child.Id), after.Select(child => child.Id));
    }

    [Fact]
    public async Task RootPathReplacedBySymlinkIsAnIdentityMismatch()
    {
        using var tree = new TestTree();
        var real = tree.RootPath + "-real";
        Directory.Move(tree.RootPath, real);
        File.CreateSymbolicLink(tree.RootPath, real);

        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.ListAsync(tree.RootNode)));
    }
}
