using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A file replaced by another of its size and modification time, as unpacking a newer archive with fixed times does, is an
/// edit of it, however the first file was found and however the second takes its name.
/// </summary>
public sealed class SameSizeAndTimeTests
{
    private static readonly DateTime Pinned = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Both files are written while the watcher sees them, the second after the first is deleted.</summary>
    [Fact]
    public async Task AFileUnpackedAgainWhileWatchedReachesTheRemote()
    {
        await using var world = await StartedAsync();

        // The first pass reads the root whole, so what is written after it is found by the watcher alone.
        await world.SyncAsync();
        Place(world.Full("f.bin"), Content("f", 1));
        await world.SyncAsync();
        var node = world.RemoteNode("f.bin")!.Id;

        File.Delete(world.Full("f.bin"));
        Place(world.Full("f.bin"), Content("f", 2));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("f.bin")!.Id);
    }

    /// <summary>The first file is found by a listing, and the second is written elsewhere and renamed over it.</summary>
    [Fact]
    public async Task AFileRenamedOverOneFoundByAListingReachesTheRemote()
    {
        await using var world = new World();
        Place(world.Full("f.bin"), Content("f", 1));
        await world.StartHostAsync();
        await world.SyncAsync();
        var node = world.RemoteNode("f.bin")!.Id;

        var beside = Path.Combine(world.Container, "f.bin");
        Place(beside, Content("f", 2));
        File.Move(beside, world.Full("f.bin"), overwrite: true);
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("f.bin")!.Id);
    }

    /// <summary>The second file takes the first one's place while nothing watches, and the next start's listing finds it.</summary>
    [Fact]
    public async Task AFileReplacedWhileStoppedReachesTheRemote()
    {
        await using var world = new World();
        Place(world.Full("f.bin"), Content("f", 1));
        await world.StartHostAsync();
        await world.SyncAsync();
        await world.StopHostAsync();

        File.Delete(world.Full("f.bin"));
        Place(world.Full("f.bin"), Content("f", 2));
        await world.StartHostAsync();
        await world.SyncAsync();

        world.AssertConverged();
    }

    /// <summary>
    /// A file downloaded into a folder made for it in the same pass raises no event there, since nothing watches the folder
    /// yet. A program that rewrites it in place after a whole read, and puts its time back, has changed it all the same.
    /// </summary>
    [Fact]
    public async Task ADownloadedFileRewrittenInPlaceReachesTheRemote()
    {
        await using var world = await StartedAsync();
        await world.SyncAsync();
        world.WebAddFile("d/f.bin", Content("f", 1));
        await world.SyncAsync();
        world.LocalEvents.RequestRescan();
        await world.SyncAsync();

        var modified = File.GetLastWriteTimeUtc(world.Full("d/f.bin"));
        File.WriteAllBytes(world.Full("d/f.bin"), Content("f", 2));
        File.SetLastWriteTimeUtc(world.Full("d/f.bin"), modified);
        await world.SyncAsync();
        world.LocalEvents.RequestRescan();
        await world.SyncAsync();

        world.AssertConverged();
    }

    /// <summary>
    /// On a store from before a stamp started at its distance, a file that took its time from another and has no digest is
    /// sent once more, and one whose digest shows it was read is not. Later whole reads send neither.
    /// </summary>
    [Fact]
    public async Task AnOlderStoreSendsOnceWhatItCannotVouchFor()
    {
        await using var world = new World();
        Place(world.Full("read.bin"), Content("read", 1));
        Place(world.Full("unread.bin"), Content("unread", 1));
        var read = AtStampZero(world, "read.bin", DriveLinux.Testing.Sha1.Of(Content("read", 1)));
        var unread = AtStampZero(world, "unread.bin", DriveLinux.Testing.Sha1.Of(Content("unread", 1)));
        world.Local.ContentBaselines.Put(read.Identity, read.Baseline);
        world.Local.ContentBaselines.Put(unread.Identity, unread.Baseline);
        await world.StartHostAsync();
        await world.SyncAsync();
        world.RemoteEffects();
        world.Local.ContentBaselines.Put(unread.Identity, unread.Baseline with { Sha1 = null });

        world.LocalEvents.RequestRescan();
        await world.SyncAsync();
        Assert.Equal(("write-revision", "unread.bin"), Assert.Single(world.RemoteEffects()));

        world.LocalEvents.RequestRescan();
        await world.SyncAsync();
        Assert.Empty(world.RemoteEffects());
        world.AssertConverged();
    }

    /// <summary>A file's own identity, and its baseline as an older client stored it: at stamp zero whatever its times.</summary>
    private static (long Identity, ContentBaseline Baseline) AtStampZero(World world, string name, byte[] digest)
    {
        using var handle = File.OpenHandle(world.Full(name));
        var stat = DriveLinux.Local.Native.Linux.Stat(handle);
        Assert.True(ConfinedRoot.TryIdentity(handle, stat, out var identity));
        return (identity, new ContentBaseline(
            (long)stat.Size,
            (stat.ModifiedSeconds * 1_000_000_000) + stat.ModifiedNanoseconds,
            (stat.ChangedSeconds * 1_000_000_000) + stat.ChangedNanoseconds,
            digest,
            Stamp: 0));
    }

    private static void Place(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, Pinned);
    }
}
