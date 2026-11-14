using System.Text;
using DriveLinux.Service.Remote;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// A name Proton holds and Linux cannot, longer than 255 bytes in UTF-8 though within Proton's 255 characters, is held
/// locally shortened in bytes, keeping a file's extension, and stays whole on Proton: a move keeps it, and only a rename
/// to another name changes it.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private static readonly string LongStem = string.Concat(Enumerable.Repeat("é", 150));

    [Fact]
    public async Task ANameLinuxCannotHoldIsListedShortenedInBytesWithItsExtension()
    {
        var drive = Tree();
        drive.Add(File("vol~long", Root, LongStem + ".pdf", "vol~long~r1", 3));
        drive.Add(Folder("vol~longdir", Root, LongStem + LongStem[..20]));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var listed = await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel));
        var file = Assert.Single(listed, node => node.Id == "vol~long").Name;
        var folder = Assert.Single(listed, node => node.Id == "vol~longdir").Name;

        Assert.Equal(string.Concat(Enumerable.Repeat("é", 125)) + ".pdf", file);
        Assert.Equal(string.Concat(Enumerable.Repeat("é", 127)), folder);
        Assert.All(listed, node => Assert.InRange(Encoding.UTF8.GetByteCount(node.Name), 1, 255));
        Assert.Equal(file, (await client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~long"), Cancel)).Name);
    }

    [Fact]
    public async Task AMoveOfAShortenedNameKeepsTheWholeNameOnProton()
    {
        var full = LongStem + ".pdf";
        var drive = Tree();
        drive.Add(File("vol~long", Root, full, "vol~long~r1", 3));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var local = (await client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~long"), Cancel)).Name;
        var seen = NodeInfo<string>.File().WithId("vol~long").WithParentId(Root).WithName(local).WithRevisionId("vol~long~r1").WithSize(3);

        await client.MoveAsync(seen, NodeInfo<string>.File().WithParentId("vol~docs").WithName(local), Cancel);

        Assert.Contains($"move vol~long from {Root}/{full} to vol~docs/{full}", drive.Changes);
    }

    [Fact]
    public async Task ARenameOfAShortenedNameReachesProtonUnderTheNewName()
    {
        var drive = Tree();
        drive.Add(File("vol~long", Root, LongStem + ".pdf", "vol~long~r1", 3));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var local = (await client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~long"), Cancel)).Name;
        var seen = NodeInfo<string>.File().WithId("vol~long").WithParentId(Root).WithName(local).WithRevisionId("vol~long~r1").WithSize(3);

        await client.MoveAsync(seen, NodeInfo<string>.File().WithParentId(Root).WithName("short.pdf"), Cancel);

        Assert.Contains($"move vol~long from {Root}/{LongStem}.pdf to {Root}/short.pdf", drive.Changes);
    }

    /// <summary>A Proton-native document whose name was shortened to keep its extension keeps its whole name on Proton when it moves.</summary>
    [Fact]
    public async Task AMoveOfAShortenedNativeDocumentKeepsItsWholeNameOnProton()
    {
        var full = new string('n', 255);
        var drive = Tree();
        drive.Add(Native("vol~plan", Root, full, Doc));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = NodeInfo<string>.File().WithId("vol~plan").WithParentId(Root).WithName(new string('n', 245) + ".protondoc").WithRevisionId("vol~plan~r1");

        await client.MoveAsync(seen, NodeInfo<string>.File().WithParentId("vol~docs").WithName(new string('n', 245) + ".protondoc"), Cancel);

        Assert.Contains($"move vol~plan from {Root}/{full} to vol~docs/{full}", drive.Changes);
    }

    [Fact]
    public async Task AChangeToANodeWithALongNameCarriesItsShortenedName()
    {
        var drive = Tree();
        drive.Add(File("vol~long", "vol~docs", LongStem + ".pdf", "vol~long~r1", 3));
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~long", "vol~docs"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entry = Assert.Single(Assert.Single(batches).Entries);
        var local = string.Concat(Enumerable.Repeat("é", 125)) + ".pdf";
        Assert.Equal((local, $"docs/{local}"), (entry.Name, entry.Path));
    }
}
