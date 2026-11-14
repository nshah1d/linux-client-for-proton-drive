using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// A listing that leaves out a file the engine knows reads to the engine as that file's deletion, so what the engine holds
/// by identity, under any name, stays in every listing, whatever its name looks like and whatever the watcher holds.
/// </summary>
public sealed class WatcherKnownObjectTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// A file renamed where no watch could see it, to a name extending a sibling's, is shown by the folder's first listing
    /// because the store holds its identity, while a file of that shape the store holds nothing of stays out.
    /// </summary>
    [Fact]
    public async Task AFoldersFirstListingShowsAFileTheEngineHoldsUnderAnotherName()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        tree.Write("notes.md.bak", "a file the engine holds as old.txt");
        tree.Write("notes.md.old.1", "a temporary the engine never knew");
        var known = (await tree.FileInfoAsync("notes.md.bak")).Id;
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1)
        {
            EngineHoldsName = (_, name) => name is "notes.md" or "old.txt",
            EngineHoldsObject = identity => identity == known,
        };
        watcher.Enable();
        await watcher.GetEventsAsync();

        var listed = (await tree.ListAsync(tree.RootNode)).Select(child => child.Name).ToList();
        Assert.Contains("notes.md.bak", listed);
        Assert.DoesNotContain("notes.md.old.1", listed);
    }

    /// <summary>
    /// In a folder already listed, a file renamed to a name extending a sibling's is shown by a listing made before the
    /// watcher reads the rename, while a new file of that shape stays out until it does.
    /// </summary>
    [Fact]
    public async Task AListingShowsAFileTheEngineHoldsBeforeTheWatcherReadsItsRename()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        tree.Write("old.txt", "two");
        long known = 0;
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1)
        {
            EngineHoldsName = (_, name) => name is "notes.md" or "old.txt",
            EngineHoldsObject = identity => identity == known,
        };
        watcher.Enable();
        await watcher.GetEventsAsync();
        known = (await tree.ListAsync(tree.RootNode)).Single(child => child.Name == "old.txt").Id;

        File.Move(tree.Full("old.txt"), tree.Full("notes.md.bak"));
        tree.Write("notes.md.tmp.1", "a temporary the engine never knew");

        var listed = (await tree.ListAsync(tree.RootNode)).Select(child => child.Name).ToList();
        Assert.Contains("notes.md.bak", listed);
        Assert.DoesNotContain("notes.md.tmp.1", listed);
    }

    /// <summary>
    /// A file the engine holds, renamed over a name the watcher holds for a writer before the watcher reads the rename, is
    /// shown, and describing it ends the hold.
    /// </summary>
    [Fact]
    public async Task AFileTheEngineHoldsRenamedOverAHeldNameIsListed()
    {
        using var tree = new TestTree();
        tree.Write("notes.md", "one");
        tree.Write("old.txt", "two");
        long known = 0;
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1)
        {
            EngineHoldsName = (_, name) => name is "notes.md" or "old.txt",
            EngineHoldsObject = identity => identity == known,
        };
        watcher.Enable();
        await watcher.GetEventsAsync();
        known = (await tree.ListAsync(tree.RootNode)).Single(child => child.Name == "old.txt").Id;

        await using (var writer = new FileStream(tree.Full("notes.md.tmp.1"), FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(new byte[16], Cancel);
            await writer.FlushAsync(Cancel);
            await watcher.GetEventsAsync();
            Assert.Equal(1, watcher.HeldCount);
            Assert.DoesNotContain(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.tmp.1");

            File.Move(tree.Full("old.txt"), tree.Full("notes.md.tmp.1"), overwrite: true);
            Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "notes.md.tmp.1");
            Assert.Equal(0, watcher.HeldCount);
        }
    }

    /// <summary>
    /// A file the engine holds, written before its folder's first listing, is held by the watcher and shown by that listing,
    /// since the store holds its name. The listing's description ends the hold, so the writer's next write leaves the file
    /// in every later listing rather than taking it for a new file.
    /// </summary>
    [Fact]
    public async Task AFileTheEngineHoldsStaysInEveryListingWhileItsWriterWrites()
    {
        using var tree = new TestTree();
        tree.Write("journal.log", "one");
        using var watcher = new InotifyEventLog(tree.Client, volumeId: 1) { EngineHoldsName = (_, name) => name == "journal.log" };
        watcher.Enable();
        await watcher.GetEventsAsync();

        await using var writer = new FileStream(tree.Full("journal.log"), FileMode.Append, FileAccess.Write);
        await writer.WriteAsync(new byte[16], Cancel);
        await writer.FlushAsync(Cancel);
        await watcher.GetEventsAsync();
        Assert.Equal(1, watcher.HeldCount);
        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "journal.log");
        Assert.Equal(0, watcher.HeldCount);

        await writer.WriteAsync(new byte[16], Cancel);
        await writer.FlushAsync(Cancel);
        await watcher.GetEventsAsync();
        Assert.Contains(await tree.ListAsync(tree.RootNode), child => child.Name == "journal.log");
    }
}
