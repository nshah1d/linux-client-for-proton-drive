using DriveLinux.Testing;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>What a count of a tree includes, which decides whether a folder fits what the service can hold.</summary>
public sealed class TreeCountTests
{
    [Fact]
    public void TheFolderItselfIsADirectoryAndEveryFileBeneathItCounts()
    {
        using var tree = new TestTree();
        tree.Write("a/b/one", "x");
        tree.Write("two", "x");

        Assert.Equal((2, 3), TreeCount.Of(tree.RootPath, fileLimit: null, directoryLimit: null, cancellationToken: TestTree.Cancel));
    }

    [Fact]
    public void ARecoveryAreaAtTheTopIsLeftOut()
    {
        using var tree = new TestTree();
        tree.Write($"{RecoveryArea.FolderName}/kept/one", "x");
        tree.Write("two", "x");

        Assert.Equal((1, 1), TreeCount.Of(tree.RootPath, fileLimit: null, directoryLimit: null, cancellationToken: TestTree.Cancel));
    }

    [Fact]
    public void ALinkToADirectoryIsNotFollowed()
    {
        using var tree = new TestTree();
        tree.Write("real/one", "x");
        Directory.CreateSymbolicLink(tree.Full("linked"), tree.Full("real"));

        Assert.Equal(1, TreeCount.Of(tree.RootPath, fileLimit: null, directoryLimit: null, cancellationToken: TestTree.Cancel).Files);
    }

    [Fact]
    public void ACountGivenUpEndsAtOnce()
    {
        using var tree = new TestTree();
        tree.Write("a/f", "x");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.Throws<OperationCanceledException>(() => TreeCount.Of(tree.RootPath, null, null, cancel.Token));
    }

    [Fact]
    public void ACountStopsOnePastEitherLimit()
    {
        using var tree = new TestTree();
        foreach (var name in Enumerable.Range(0, 20))
        {
            tree.Write($"d{name}/f", "x");
        }

        Assert.Equal(4, TreeCount.Of(tree.RootPath, fileLimit: 3, directoryLimit: null, cancellationToken: TestTree.Cancel).Files);
        Assert.Equal(4, TreeCount.Of(tree.RootPath, fileLimit: null, directoryLimit: 3, cancellationToken: TestTree.Cancel).Directories);
    }

    [Fact]
    public void NothingIsCountedPastADirectoryOnAnotherFileSystem()
    {
        using var tree = new TestTree();
        tree.Write("sub/seen", "x");
        Directory.CreateDirectory(tree.Full("sub/mounted"));
        Os.MountTmpfs(tree.Full("sub/mounted"));
        try
        {
            File.WriteAllText(tree.Full("sub/mounted/unseen"), "x");
            Directory.CreateDirectory(tree.Full("sub/mounted/deeper"));

            Assert.Equal((1, 3), TreeCount.Of(tree.RootPath, fileLimit: null, directoryLimit: null, cancellationToken: TestTree.Cancel));
        }
        finally
        {
            Os.Unmount(tree.Full("sub/mounted"));
        }
    }
}
