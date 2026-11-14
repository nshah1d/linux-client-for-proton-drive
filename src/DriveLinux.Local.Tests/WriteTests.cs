using System.Text;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

public sealed class WriteTests
{
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("downloaded content");
    private static readonly string[] OnlyTheRevisedFile = ["f.txt"];

    [Fact]
    public async Task NewFileAppearsOnlyWhenComplete()
    {
        using var tree = new TestTree();
        var modified = new DateTime(2024, 1, 2, 3, 4, 5, 600, DateTimeKind.Utc);
        var target = FileAt("new.txt").WithParentId(tree.RootId).WithLastWriteTimeUtc(modified);

        NodeInfo<long> result;
        await using (var revision = await tree.Client.CreateFileAsync(target, null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            Assert.False(File.Exists(tree.Full("new.txt")));
            Assert.Single(tree.TemporaryFiles());

            result = await revision.FinishAsync(VerifiedSha1(Content), Cancel);
        }

        Assert.Equal(Content, await File.ReadAllBytesAsync(tree.Full("new.txt"), Cancel));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(tree.Full("new.txt")));
        Assert.Empty(tree.TemporaryFiles());
        Assert.Equal((await tree.FileInfoAsync("new.txt")).Id, result.Id);
        Assert.Equal(Content.Length, result.Size);
    }

    [Fact]
    public async Task NewFileRefusesAnExistingName()
    {
        using var tree = new TestTree();
        tree.Write("taken.txt", "already here");

        Assert.Equal(
            FileSystemErrorCode.DuplicateName,
            await FailureOf(() => tree.Client.CreateFileAsync(FileAt("taken.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel)));
        Assert.Equal("already here", await File.ReadAllTextAsync(tree.Full("taken.txt"), Cancel));
    }

    [Fact]
    public async Task NameTakenDuringTheWriteIsRefusedAndTheTemporaryFileRemoved()
    {
        using var tree = new TestTree();

        await using (var revision = await tree.Client.CreateFileAsync(FileAt("race.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            tree.Write("race.txt", "written locally meanwhile");

            Assert.Equal(FileSystemErrorCode.DuplicateName, await FailureOf(() => revision.FinishAsync(FileContentChecksum.Empty, Cancel)));
        }

        Assert.Equal("written locally meanwhile", await File.ReadAllTextAsync(tree.Full("race.txt"), Cancel));
        Assert.Empty(tree.TemporaryFiles());
    }

    [Fact]
    public async Task VerifiedChecksumMismatchKeepsNothing()
    {
        using var tree = new TestTree();

        await using (var revision = await tree.Client.CreateFileAsync(FileAt("bad.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            Assert.Equal(
                FileSystemErrorCode.IntegrityFailure,
                await FailureOf(() => revision.FinishAsync(VerifiedSha1(Encoding.UTF8.GetBytes("other content")), Cancel)));
        }

        Assert.False(File.Exists(tree.Full("bad.txt")));
        Assert.Empty(tree.TemporaryFiles());
    }

    [Fact]
    public async Task AbandonedWriteLeavesNoTemporaryFile()
    {
        using var tree = new TestTree();

        await using (var revision = await tree.Client.CreateFileAsync(FileAt("left.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
        }

        Assert.False(File.Exists(tree.Full("left.txt")));
        Assert.Empty(tree.TemporaryFiles());
    }

    [Fact]
    public async Task RootReplacedDuringTheWriteReceivesNothing()
    {
        using var tree = new TestTree();
        var moved = tree.RootPath + "-moved";

        await using (var revision = await tree.Client.CreateFileAsync(FileAt("new.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            Directory.Move(tree.RootPath, moved);
            Directory.CreateDirectory(tree.RootPath);

            Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => revision.FinishAsync(FileContentChecksum.Empty, Cancel)));
        }

        Assert.Empty(Directory.GetFileSystemEntries(tree.RootPath));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
    }

    [Fact]
    public async Task RevisionReplacesTheContentAtomically()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "old");
        var original = await tree.FileInfoAsync("f.txt");

        NodeInfo<long> result;
        await using (var revision = await tree.Client.CreateRevisionAsync(original, Content.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            Assert.Equal("old", await File.ReadAllTextAsync(tree.Full("f.txt"), Cancel));
            result = await revision.FinishAsync(VerifiedSha1(Content), Cancel);
            Assert.True(revision.BackupInfo.IsEmpty);
        }

        Assert.Equal(Content, await File.ReadAllBytesAsync(tree.Full("f.txt"), Cancel));
        Assert.Equal(OnlyTheRevisedFile, Directory.GetFileSystemEntries(tree.RootPath).Select(Path.GetFileName));
        Assert.NotEqual(original.Id, result.Id);
    }

    [Fact]
    public async Task RevisionWithBackupKeepsThePreviousBytesBeside()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "old");
        var original = (await tree.FileInfoAsync("f.txt")).WithAttributes(FileAttributes.Normal | FileAttributes.Archive);

        await using (var revision = await tree.Client.CreateRevisionAsync(original, Content.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            await revision.FinishAsync(FileContentChecksum.Empty, Cancel);

            var backup = Assert.Single(Directory.GetFiles(tree.RootPath, "f (# Edit conflict *C #).txt"));
            Assert.Equal("old", await File.ReadAllTextAsync(backup, Cancel));
            Assert.Equal(Path.GetFileName(backup), revision.BackupInfo.Name);
        }

        Assert.Equal(Content, await File.ReadAllBytesAsync(tree.Full("f.txt"), Cancel));
    }

    [Fact]
    public async Task RevisionRefusesAFileChangedBeforeCommit()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "old");
        var original = await tree.FileInfoAsync("f.txt");

        await using (var revision = await tree.Client.CreateRevisionAsync(original, Content.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel))
        {
            await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
            await File.AppendAllTextAsync(tree.Full("f.txt"), " and a local edit", Cancel);

            Assert.Equal(FileSystemErrorCode.MetadataMismatch, await FailureOf(() => revision.FinishAsync(FileContentChecksum.Empty, Cancel)));
        }

        Assert.Equal("old and a local edit", await File.ReadAllTextAsync(tree.Full("f.txt"), Cancel));
        Assert.Empty(tree.TemporaryFiles());
    }

    [Fact]
    public async Task DirectoryCreationRefusesDuplicatesAndWrongParents()
    {
        using var tree = new TestTree();

        var created = await tree.Client.CreateDirectoryAsync(DirectoryAt("d").WithParentId(tree.RootId), Cancel);

        Assert.Equal((await tree.DirectoryInfoAsync("d")).Id, created.Id);
        Assert.Equal(FileSystemErrorCode.DuplicateName, await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt("d").WithParentId(tree.RootId), Cancel)));
        Assert.Equal(FileSystemErrorCode.IdentityMismatch, await FailureOf(() => tree.Client.CreateDirectoryAsync(DirectoryAt("d/e").WithParentId(12345), Cancel)));
        Assert.False(Directory.Exists(tree.Full("d/e")));
    }
}
