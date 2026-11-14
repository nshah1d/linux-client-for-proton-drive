using DriveLinux.Local;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Local changes of every shape: saves through a temporary file, a file added and deleted before upload, rename chains, a
/// file replaced by a folder, content rewritten during synchronisation, unusual and hostile names, hard links and invalid
/// names, a directory swapped for a symlink, and a rename onto a temporary name.
/// </summary>
public sealed class ChangeTests
{
    [Fact]
    public async Task EditorSavesThroughATemporaryFileConverge()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("doc.txt", Content("doc", 1));
        world.WriteLocal("notes.txt", Content("notes", 1));
        await world.SyncAsync();

        // Writes a new file and renames it over the original, as editors that save atomically do.
        world.WriteLocal(".doc.txt.swp", Content("doc", 2));
        File.Move(world.Full(".doc.txt.swp"), world.Full("doc.txt"), overwrite: true);

        // Keeps the original under a backup name and writes a fresh file in its place.
        File.Move(world.Full("notes.txt"), world.Full("notes.txt~"));
        world.WriteLocal("notes.txt", Content("notes", 2));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(Content("doc", 2), world.RemoteNode("doc.txt")!.Content);
        Assert.Equal(Content("notes", 2), world.RemoteNode("notes.txt")!.Content);
        Assert.DoesNotContain(world.RemoteSnapshot().Keys, path => path.Contains("(# ", StringComparison.Ordinal) || path.Contains(".swp", StringComparison.Ordinal));
    }

    /// <summary>
    /// A file seen by a pass and deleted before any upload of it is committed leaves nothing on the remote. The pass that
    /// sees it has its upload refused, so nothing is committed whether the engine holds back a file written within its
    /// upload delay or the pass runs past that delay and tries.
    /// </summary>
    [Fact]
    public async Task FileAddedAndDeletedBeforeUploadLeavesNoGhost()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("keep.txt", Content("keep", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        world.Remote.FailBeforeCommit = (operation, path) => operation == "create-file" && path == "brief.txt" ? FileSystemErrorCode.NetworkError : null;
        world.WriteLocal("brief.txt", Content("brief", 1));
        await world.Host!.RunUntilQuiescentAsync(maxPasses: 1, Cancel);
        world.Remote.FailBeforeCommit = null;
        File.Delete(world.Full("brief.txt"));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.DoesNotContain(world.RemoteEffects(), effect => effect.Path.StartsWith("brief", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenameChainEndsAtOneRemoteObject()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("g.txt", Content("g", 1));
        await world.SyncAsync();
        var identity = world.RemoteNode("g.txt")!.Id;

        File.Move(world.Full("g.txt"), world.Full("h.txt"));
        File.Move(world.Full("h.txt"), world.Full("i.txt"));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(identity, world.RemoteNode("i.txt")!.Id);
    }

    [Fact]
    public async Task FileReplacedByAFolderConvergesWithoutLosingContent()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("x", Content("x", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        File.Delete(world.Full("x"));
        world.WriteLocal("x/inside.txt", Content("inside", 1));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.True(world.RemoteNode("x")!.IsDirectory);
        Assert.Contains(world.RemoteEffects(), effect => effect.Operation == "trash" && effect.Path.StartsWith('x'));
    }

    /// <summary>A file written to throughout a synchronisation settles at its final bytes on both sides.</summary>
    [Fact]
    public async Task FileRewrittenDuringSynchronisationSettlesAtItsFinalBytes()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("keep.txt", Content("keep", 1));
        await world.SyncAsync();

        var writing = Task.Run(
            async () =>
            {
                await using var stream = new FileStream(world.Full("growing.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                for (var chunk = 0; chunk < 120; chunk++)
                {
                    await stream.WriteAsync(Content("growing", chunk, 512), Cancel);
                    await stream.FlushAsync(Cancel);
                    await Task.Delay(50, Cancel);
                }
            },
            Cancel);
        await world.Host!.RunUntilQuiescentAsync(maxPasses: 6, Cancel);
        await writing;
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(await File.ReadAllBytesAsync(world.Full("growing.log"), Cancel), world.RemoteNode("growing.log")!.Content);
    }

    [Fact]
    public async Task SourceChangedBeforeUploadReachesTheRemoteAsItsFinalVersion()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("keep.txt", Content("keep", 1));
        await world.SyncAsync();

        world.WriteLocal("moving.bin", Content("moving", 1, 40_000));
        await world.Host!.RunUntilQuiescentAsync(maxPasses: 1, Cancel);
        world.WriteLocal("moving.bin", Content("moving", 2, 60_000));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(Content("moving", 2, 60_000), world.RemoteNode("moving.bin")!.Content);
    }

    [Fact]
    public async Task UnusualNamesMapExactlyAndSpecialFilesStayVisiblyOut()
    {
        await using var world = await StartedAsync();
        var composed = "café.txt";
        var decomposed = "café.txt";
        var longName = new string('n', 240) + ".txt";
        var deep = string.Join('/', Enumerable.Range(0, 30).Select(level => $"level{level}")) + "/bottom.txt";
        world.WriteLocal(composed, Content("composed", 1));
        world.WriteLocal(decomposed, Content("decomposed", 1));
        world.WriteLocal("case/Readme.md", Content("readme", 1));
        world.WriteLocal("case/README.md", Content("README", 1));
        world.WriteLocal("with space & symbols #1.txt", Content("space", 1));
        world.WriteLocal(longName, Content("long", 1));
        world.WriteLocal(deep, Content("deep", 1));
        Os.Fifo(world.Full("pipe"));

        await world.SyncAsync(maxPasses: 80);

        Assert.NotNull(world.RemoteNode(composed));
        Assert.NotNull(world.RemoteNode(decomposed));
        Assert.NotNull(world.RemoteNode(longName));
        Assert.NotNull(world.RemoteNode(deep));
        Assert.NotNull(world.RemoteNode("with space & symbols #1.txt"));
        Assert.Null(world.RemoteNode("pipe"));
        Assert.Contains(world.Coverage.Gaps, gap => gap is { RelativePath: "pipe", Kind: CoverageGapKind.UnsupportedObject });

        // Names differing only in case hold their directory unchanged and are reported, never renamed.
        Assert.Empty(world.RemoteNode("case")!.Children);
        Assert.True(File.Exists(world.Full("case/Readme.md")));
        Assert.True(File.Exists(world.Full("case/README.md")));
        Assert.Equal(2, world.Coverage.Gaps.Count(gap => gap.Kind == CoverageGapKind.CaseCollision));
        var withoutHeldDirectory = world.LocalSnapshot().Where(entry => !entry.Key.StartsWith("case/", StringComparison.Ordinal));
        Assert.Equal(withoutHeldDirectory, world.RemoteSnapshot());
    }

    /// <summary>
    /// Names Proton hands over are written only as one valid component beneath the root: a dot name, a name holding a
    /// slash or a name too long for the file system creates nothing anywhere, while an ordinary name beside them, and one
    /// holding a line break, which a Linux name may, arrive exactly.
    /// </summary>
    [Fact]
    public async Task HostileNamesFromTheRemoteWriteNothingOutsideOneComponent()
    {
        await using var world = await StartedAsync();
        var before = Directory.GetFileSystemEntries(world.Container, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray();
        var hostile = new[] { "..", ".", "up/../../escaped.txt", new string('x', 300) };
        var entries = new List<EventLogEntry<string>>();
        foreach (var name in hostile)
        {
            entries.Add(world.Remote.EntryFor(world.RemoteTree.File(world.RemoteTree.Root, name, Content(name, 1)), EventLogChangeType.Created));
        }

        world.RemoteEvents.Push([.. entries]);
        world.WebAddFile("ordinary.txt", Content("ordinary", 1));
        world.WebAddFile("line\nbreak.txt", Content("line", 1));

        // The hostile names stay failing on every pass, so the engine is run for its passes rather than to a settled state.
        await world.Host!.RunUntilQuiescentAsync(10, Cancel);

        Assert.Equal(Content("ordinary", 1), await File.ReadAllBytesAsync(world.Full("ordinary.txt"), Cancel));
        Assert.Equal(Content("line", 1), await File.ReadAllBytesAsync(world.Full("line\nbreak.txt"), Cancel));
        Assert.Equal(before, Directory.GetFileSystemEntries(world.Container, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(Path.Combine(world.Container, "escaped.txt")));
        Assert.Equal(["line\nbreak.txt", "ordinary.txt"], Directory.GetFileSystemEntries(world.RootPath).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task HardLinkAndInvalidNameAfterSyncHoldTheirDirectoriesUnchanged()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("h/f.txt", Content("f", 1));
        world.WriteLocal("n/g.txt", Content("g", 1));
        await world.SyncAsync();
        var before = world.RemoteSnapshot();
        world.RemoteEffects();

        Os.HardLink(world.Full("h/f.txt"), world.Full("h/link.txt"));
        Os.FileWithRawName(world.Full("n"), [0x62, 0xFE]);
        File.Delete(world.Full("n/g.txt"));
        await world.SyncAsync();

        Assert.Equal(before, world.RemoteSnapshot());
        Assert.Empty(world.RemoteEffects());
        Assert.Contains(world.Coverage.Gaps, gap => gap.Kind == CoverageGapKind.HardLink);
        Assert.Contains(world.Coverage.Gaps, gap => gap.Kind == CoverageGapKind.InvalidName);
    }

    [Fact]
    public async Task DirectorySwappedForASymlinkNeverLeaksOutsideTheRoot()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/f.txt", Content("f", 1));
        await world.SyncAsync();
        var identity = world.RemoteNode("d")!.Id;
        var outside = Path.Combine(world.Container, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "never synchronised", Cancel);

        Directory.Move(world.Full("d"), world.Full("d-real"));
        File.CreateSymbolicLink(world.Full("d"), outside);
        await world.SyncAsync();

        Assert.Equal(identity, world.RemoteNode("d-real")!.Id);
        Assert.Null(world.RemoteNode("d"));
        Assert.DoesNotContain(world.RemoteSnapshot().Keys, path => path.EndsWith("secret.txt", StringComparison.Ordinal));
        Assert.Equal("secret.txt", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(outside))));
    }

    /// <summary>
    /// The engine's fixed filter ignores temporary names, so a synchronised file renamed onto one leaves the synchronised
    /// set: its remote copy goes to Trash, from which it can be restored, and its bytes stay on disk under the new name.
    /// </summary>
    [Fact]
    public async Task FileRenamedOntoATemporaryNameLeavesSynchronisationRecoverably()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("report.txt", Content("report", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        File.Move(world.Full("report.txt"), world.Full("report.tmp"));
        await world.SyncAsync();

        Assert.Equal(("trash", "report.txt (1 objects)"), Assert.Single(world.RemoteEffects()));
        Assert.Contains("report.txt", world.Remote.Trash);
        Assert.Equal(Content("report", 1), await File.ReadAllBytesAsync(world.Full("report.tmp"), Cancel));
    }
}
