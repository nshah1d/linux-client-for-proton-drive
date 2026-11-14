using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A file saved as editors save it: written to a temporary file beside it, then renamed over it. The remote echoes the
/// client's own changes, as Proton's change feed does, so every removal the client makes comes back as a deletion that
/// carries the removed node's path.
/// </summary>
public sealed class SaveThroughRenameTests
{
    private const string Temporary = "doc.md.tmp.4242.0123456789ab";

    /// <summary>
    /// A pass that reads the temporary file while its writer still has it open must not make the rename a move over the
    /// original: the save stays an edit of the same remote node, nothing is trashed, and no copy is kept in recovery.
    /// </summary>
    [Fact]
    public async Task SaveWhoseTemporaryFileAPassReadsWhileOpenStaysAnEdit()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")!.Id;
        world.RemoteEffects(root);

        var temporary = Path.Combine(world.RootPath("r"), Temporary);
        await using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(Content("doc", 2).AsMemory(0, 1024), Cancel);
            await writer.FlushAsync(Cancel);
            await world.PassAsync();
            await writer.WriteAsync(Content("doc", 2).AsMemory(1024), Cancel);
        }

        File.Move(temporary, Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
        await SettleAsync(world);

        Assert.Equal(Content("doc", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.md"), Cancel));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md");
        Assert.NotNull(node);
        Assert.Equal(original, node.Id);
        Assert.Equal(Content("doc", 2), node.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A temporary file that has been quiet long enough to be reported, and is renamed over the original afterwards,
    /// becomes a new object at the original's name while the original is removed from Proton. The echo of that removal
    /// carries the original's path, which now holds the saved file: the saved file stays where it was saved, on both
    /// sides, and nothing is kept in recovery or renamed as a clash.
    /// </summary>
    [Fact]
    public async Task EchoOfTheClientsOwnRemovalLeavesTheFileNowAtThatPath()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.Write("r", Temporary, Content("doc", 2));
        await world.PassAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Cancel);
        await world.PassAsync();
        File.Move(Path.Combine(world.RootPath("r"), Temporary), Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
        await SettleAsync(world);

        Assert.Equal(Content("doc", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.md"), Cancel));
        Assert.DoesNotContain(world.Driver!.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == DeletionGuard.ConflictKind);
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(Content("doc", 2), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")?.Content);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.DoesNotContain(world.LocalSnapshot("r").Keys, path => path.Contains("(# ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Several saves in quick succession, each through its own temporary file, with a pass between each write and its
    /// rename: the file ends as one remote node with the last save's bytes, never in recovery.
    /// </summary>
    [Fact]
    public async Task BurstOfSavesEachReadMidWayEndsAsOneEditedNode()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")!.Id;

        for (var version = 2; version <= 6; version++)
        {
            var temporary = Path.Combine(world.RootPath("r"), $"doc.md.tmp.4242.{version:x12}");
            await File.WriteAllBytesAsync(temporary, Content("doc", version), Cancel);
            await world.PassAsync();
            File.Move(temporary, Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
            await world.PassAsync();
        }

        await SettleAsync(world);

        Assert.Equal(Content("doc", 6), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.md"), Cancel));
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 6), node?.Content);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A whole read of the root that lists the directory while a save's temporary file is still open must not show the
    /// engine that file: the rename stays an edit of the same remote node and nothing is trashed.
    /// </summary>
    [Fact]
    public async Task SaveWhoseTemporaryFileAWholeReadListsWhileOpenStaysAnEdit()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")!.Id;
        world.RemoteEffects(root);

        var temporary = Path.Combine(world.RootPath("r"), Temporary);
        await using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(Content("doc", 2).AsMemory(0, 1024), Cancel);
            await writer.FlushAsync(Cancel);
            world.Driver!.RequestLocalVerification();
            await world.PassAsync();
            await writer.WriteAsync(Content("doc", 2).AsMemory(1024), Cancel);
        }

        File.Move(temporary, Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
        await SettleAsync(world);

        Assert.Equal(Content("doc", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.md"), Cancel));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 2), node?.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A whole read inside the quiet that follows a closed temporary file, before the rename, must not show the engine
    /// that file either: the save stays an edit of the same remote node, as memory emitters and rsync save.
    /// </summary>
    [Fact]
    public async Task SaveWhoseClosedTemporaryFileAWholeReadListsWithinItsQuietStaysAnEdit()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")!.Id;
        world.RemoteEffects(root);

        var temporary = Path.Combine(world.RootPath("r"), "doc.md.emit.4069335");
        await File.WriteAllBytesAsync(temporary, Content("doc", 2), Cancel);
        await world.PassAsync();
        world.Driver!.RequestLocalVerification();
        await world.PassAsync();
        File.Move(temporary, Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
        await SettleAsync(world);

        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 2), node?.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A save made while the service is stopped, a temporary file written beside the original and renamed over it as the
    /// memory emitters and the state writers do, stays an edit of the same remote node once the service starts again:
    /// the first pass after the start never trashes the original's node or creates the file anew.
    /// </summary>
    [Fact]
    public async Task SaveMadeWhileTheServiceIsStoppedStaysAnEditAfterTheStart()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md")!.Id;
        world.RemoteEffects(root);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        var temporary = Path.Combine(world.RootPath("r"), "doc.md.emit.4069335");
        await File.WriteAllBytesAsync(temporary, Content("doc", 2), Cancel);
        File.Move(temporary, Path.Combine(world.RootPath("r"), "doc.md"), overwrite: true);
        await world.StartFromStateAsync(state);
        await SettleAsync(world);

        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 2), node?.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Saves of several files in one folder, each a temporary file renamed over its original, stay edits of their own
    /// remote nodes across a stop and a start, whether the stopping driver had seen them without passing them on or they
    /// were made while it was stopped.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavesOfSeveralFilesAroundAStopStayEditsAfterTheStart(bool seenBeforeTheStop)
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        string[] names = ["a.md", "b.md", "c.md", "d.md"];
        foreach (var name in names)
        {
            world.Write("r", $"Fractures/{name}", Content(name, 1));
        }

        await world.StartDriverAsync();
        await world.PassAsync();
        var tree = world.RemoteTree(root);
        var originals = names.ToDictionary(name => name, name => tree.FindPath(tree.Root, $"Fractures/{name}")!.Id);
        world.RemoteEffects(root);

        void Save()
        {
            foreach (var name in names)
            {
                var path = Path.Combine(world.RootPath("r"), "Fractures", name);
                File.WriteAllBytes($"{path}.emit.4069335", Content(name, 2));
                File.Move($"{path}.emit.4069335", path, overwrite: true);
            }
        }

        var state = world.StateDirectory;
        if (seenBeforeTheStop)
        {
            Save();
        }

        await world.StopDriverAsync();
        if (!seenBeforeTheStop)
        {
            Save();
        }

        await world.StartFromStateAsync(state);
        await SettleAsync(world);

        tree = world.RemoteTree(root);
        foreach (var name in names)
        {
            var node = tree.FindPath(tree.Root, $"Fractures/{name}");
            Assert.Equal(originals[name], node?.Id);
            Assert.Equal(Content(name, 2), node?.Content);
        }

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Saves of several files in one folder made after the start has placed the watches but before the folder is listed,
    /// as a memory emitter's cycle lands while the first pass reads Proton's feed, stay edits of their own remote nodes:
    /// the start never trashes an original's node or creates its file anew.
    /// </summary>
    [Fact]
    public async Task SavesMadeAfterTheStartBeforeTheFolderIsListedStayEdits()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        string[] names = ["a.md", "b.md", "c.md", "d.md"];
        foreach (var name in names)
        {
            world.Write("r", $"Fractures/{name}", Content(name, 1));
        }

        await world.StartDriverAsync();
        await world.PassAsync();
        var tree = world.RemoteTree(root);
        var originals = names.ToDictionary(name => name, name => tree.FindPath(tree.Root, $"Fractures/{name}")!.Id);
        world.RemoteEffects(root);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        await world.StartFromStateAsync(state);
        var saved = false;
        world.Events(root).BeforeNextRead = () =>
        {
            foreach (var name in names)
            {
                var path = Path.Combine(world.RootPath("r"), "Fractures", name);
                File.WriteAllBytes($"{path}.emit.4069335", Content(name, 2));
                File.Move($"{path}.emit.4069335", path, overwrite: true);
            }

            saved = true;
        };

        await SettleAsync(world);

        Assert.True(saved);
        tree = world.RemoteTree(root);
        foreach (var name in names)
        {
            var node = tree.FindPath(tree.Root, $"Fractures/{name}");
            Assert.Equal(originals[name], node?.Id);
            Assert.Equal(Content(name, 2), node?.Content);
        }

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A save whose temporary file its writer still has open when the first pass after a start lists its folder stays an
    /// edit of the original's node once renamed over it: the listing never shows the engine the temporary file.
    /// </summary>
    [Fact]
    public async Task SaveOpenWhenItsFolderIsFirstListedAfterTheStartStaysAnEdit()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "Fractures/doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "Fractures/doc.md")!.Id;
        world.RemoteEffects(root);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        await world.StartFromStateAsync(state);
        var path = Path.Combine(world.RootPath("r"), "Fractures", "doc.md");
        var temporary = $"{path}.emit.4069335";
        FileStream? writer = null;
        world.Events(root).BeforeNextRead = () =>
        {
            writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
            writer.Write(Content("doc", 2).AsSpan(0, 1024));
            writer.Flush();
        };

        await world.PassAsync();
        Assert.NotNull(writer);
        await using (writer)
        {
            await writer!.WriteAsync(Content("doc", 2).AsMemory(1024), Cancel);
        }

        File.Move(temporary, path, overwrite: true);
        await SettleAsync(world);

        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "Fractures/doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 2), node?.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A save whose temporary file was opened while the service was stopped and is still open after the start, written
    /// again during the first pass and renamed over the original after it, stays an edit of the original's node: the
    /// folder's first listing leaves the temporary file out because the engine's store holds nothing of its name, and the
    /// watcher holds it from the writes it reads.
    /// </summary>
    [Fact]
    public Task SaveHeldOpenAndWrittenAcrossAStartStaysAnEdit() => SaveHeldOpenAcrossAStartAsync(writtenDuringTheFirstPass: true);

    /// <summary>
    /// The same save with its writer idle through the first pass: the listing leaves the temporary file out on the
    /// engine's store, and the watcher, with no event of it, holds it as open because a read lease finds the writer still
    /// holding it, so it is never released while being written.
    /// </summary>
    [Fact]
    public Task SaveHeldOpenAndIdleAcrossAStartStaysAnEdit() => SaveHeldOpenAcrossAStartAsync(writtenDuringTheFirstPass: false);

    private static async Task SaveHeldOpenAcrossAStartAsync(bool writtenDuringTheFirstPass)
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        world.Write("r", "Fractures/doc.md", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var original = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "Fractures/doc.md")!.Id;
        world.RemoteEffects(root);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        var path = Path.Combine(world.RootPath("r"), "Fractures", "doc.md");
        var temporary = $"{path}.tmp.4242.0123456789ab";
        await using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(Content("doc", 2).AsMemory(0, 1024), Cancel);
            await writer.FlushAsync(Cancel);
            await world.StartFromStateAsync(state);
            if (writtenDuringTheFirstPass)
            {
                world.Events(root).BeforeNextRead = () =>
                {
                    writer.Write(Content("doc", 2).AsSpan(1024, 1024));
                    writer.Flush();
                };
            }

            await world.PassAsync();

            // Past the quiet a closed new file is released, so a temporary file taken for closed while its writer still
            // has it open would reach the engine in this pass.
            await Task.Delay(InotifyEventLog.Quiet + TimeSpan.FromSeconds(1), Cancel);
            await world.PassAsync();
            await writer.WriteAsync(Content("doc", 2).AsMemory(writtenDuringTheFirstPass ? 2048 : 1024), Cancel);
        }

        File.Move(temporary, path, overwrite: true);
        await SettleAsync(world);

        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "Fractures/doc.md");
        Assert.Equal(original, node?.Id);
        Assert.Equal(Content("doc", 2), node?.Content);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// The engine's local store answers whether the engine holds a name in a folder, by the folder's identity, without
    /// regard to case, and answers nothing where there is no store to read.
    /// </summary>
    [Fact]
    public async Task TheEnginesStoreAnswersForTheNamesItHolds()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "Notes.md", Content("notes", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        var store = Directory.GetFiles(world.StateDirectory, "LocalAdapter.sqlite", SearchOption.AllDirectories).Single();
        var names = new EngineKnownNames(store, LocalCommitReceipts.LocalVolumeId);
        Assert.True(names.Holds(root.Binding.RootNodeId, "Notes.md"));
        Assert.True(names.Holds(root.Binding.RootNodeId, "notes.MD"));
        Assert.False(names.Holds(root.Binding.RootNodeId, "Notes.md.tmp.1"));
        Assert.False(names.Holds(root.Binding.RootNodeId + 1, "Notes.md"));
        Assert.Null(new EngineKnownNames(Path.Combine(world.StateDirectory, "absent.sqlite"), LocalCommitReceipts.LocalVolumeId).Holds(root.Binding.RootNodeId, "Notes.md"));
    }

    /// <summary>
    /// A new file the watcher holds while its writer keeps it open is not on Proton, so the root reads pending with the
    /// reason, never up to date; once the writer closes it, it is synchronised and the root reads up to date.
    /// </summary>
    [Fact]
    public async Task ARootHoldingAFileWhileItIsWrittenIsNotUpToDate()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        var forming = Path.Combine(world.RootPath("r"), "forming.bin");
        await using (var writer = new FileStream(forming, FileMode.CreateNew, FileAccess.Write))
        {
            await writer.WriteAsync(Content("forming", 1), Cancel);
            await writer.FlushAsync(Cancel);
            var status = Assert.Single(await world.PassAsync());
            Assert.Equal(RootState.Pending, status.State);
            Assert.Contains("being written. Each will sync when", status.Reason, StringComparison.Ordinal);
            Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "forming.bin"));
        }

        await SettleAsync(world);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(Content("forming", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "forming.bin")?.Content);
    }

    /// <summary>Passes until a new file held back for its writer has been reported and the echoes have come back.</summary>
    private static async Task SettleAsync(DriverWorld world)
    {
        await world.PassAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Cancel);
        await world.PassAsync();
        await world.PassAsync();
    }
}
