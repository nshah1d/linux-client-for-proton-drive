using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

public sealed class IdentityTests
{
    [Fact]
    public async Task RecreatedFileGetsANewIdentity()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "first");
        var first = await tree.FileInfoAsync("f.txt");

        File.Delete(tree.Full("f.txt"));
        tree.Write("f.txt", "second");
        var second = await tree.FileInfoAsync("f.txt");

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task InfoForAStaleIdentityIsAnIdentityMismatch()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "first");
        var stale = await tree.FileInfoAsync("f.txt");
        File.Delete(tree.Full("f.txt"));
        tree.Write("f.txt", "second");

        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.Client.GetInfoAsync(FileAt("f.txt").WithId(stale.Id), Cancel)));
    }

    [Fact]
    public async Task MissingObjectIsPathNotFoundAndMissingDirectoryIsDirectoryNotFound()
    {
        using var tree = new TestTree();
        tree.Write("d/present.txt", "x");

        Assert.Equal(FileSystemErrorCode.PathNotFound, await FailureOf(() => tree.FileInfoAsync("d/absent.txt")));
        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.FileInfoAsync("absent/deeper/x.txt")));
        Assert.Equal(FileSystemErrorCode.DirectoryNotFound, await FailureOf(() => tree.FileInfoAsync("d/present.txt/x.txt")));
    }

    [Fact]
    public async Task FailuresArriveThroughTheTask()
    {
        using var tree = new TestTree();

        var pending = tree.FileInfoAsync("absent.txt");

        Assert.True(pending.IsFaulted);
        Assert.Equal(FileSystemErrorCode.PathNotFound, await FailureOf(() => pending));
    }

    [Fact]
    public async Task WrongTypeIsAMetadataMismatch()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full("d"));
        tree.Write("f.txt", "x");

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => tree.FileInfoAsync("d")));
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => tree.DirectoryInfoAsync("f.txt")));
    }

    [Fact]
    public async Task ChildIdentitiesMatchBetweenListingAndLookup()
    {
        using var tree = new TestTree();
        tree.Write("d/e/f.txt", "x");

        var directory = await tree.DirectoryInfoAsync("d");
        var listed = Assert.Single(await tree.ListAsync(directory));
        var nested = Assert.Single(await tree.ListAsync(listed));
        var lookedUp = await tree.FileInfoAsync("d/e/f.txt");

        Assert.Equal(lookedUp.Id, nested.Id);
        Assert.Equal(listed.Id, nested.ParentId);
        Assert.Equal(directory.Id, listed.ParentId);
        Assert.Equal("d/e/f.txt", nested.Path);
    }
}
