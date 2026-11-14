using System.IO.MemoryMappedFiles;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>Writes through a mapping kept open across a synchronisation, none of them given a time the kernel did not stamp.</summary>
public sealed class MappedWriteTests
{
    /// <summary>
    /// The first write through the mapping dirties a page, and a write beside it raises the watcher's event, so the file's
    /// stamp advances with the page still dirty and its upload's read is the one route that cleans the page. The second
    /// write lands on that page and raises no event, so a whole read finds it, and the remote holds the last bytes before
    /// the root reads up to date.
    /// </summary>
    [Fact]
    public async Task AWriteToAMappedPageAlreadyDirtyReachesTheRemoteAtTheNextVerification()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "db.bin", new byte[4096]);
        await world.StartDriverAsync();
        await world.PassAsync();
        var path = Path.Combine(world.RootPath("r"), "db.bin");
        using var mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, 4096);

        view.Write(0, (byte)'B');
        using (var beside = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            beside.Position = 1;
            beside.WriteByte((byte)'X');
        }

        await world.PassAsync();
        var uploaded = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "db.bin")!.Content;
        Assert.Equal(((byte)'B', (byte)'X'), (uploaded[0], uploaded[1]));

        view.Write(0, (byte)'C');
        world.Driver!.RequestLocalVerification();
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal((byte)'C', File.ReadAllBytes(path)[0]);
        Assert.Equal((byte)'C', world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "db.bin")!.Content[0]);
        Assert.Equal(RootState.UpToDate, status.State);
    }
}
