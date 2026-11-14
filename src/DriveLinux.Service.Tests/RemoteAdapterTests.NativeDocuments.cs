using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// A Proton Docs document or Proton Sheets spreadsheet, whose file revision reads back empty, is held
/// locally as the placeholder Proton's own clients make, named with its native extension, and a rename of the placeholder
/// reaches Proton under the document's own name.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private const string Doc = "application/vnd.proton.doc";
    private const string Sheet = "application/vnd.proton.sheet";

    [Fact]
    public async Task AProtonNativeDocumentIsListedUnderItsNativeExtension()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", Root, "Plan", Doc));
        drive.Add(Native("vol~budget", Root, "Budget.protonsheet", Sheet));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var names = new List<string>();
        await foreach (var node in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel))
        {
            names.Add(node.Name);
        }

        Assert.Equal(["Budget.protonsheet", "Plan.protondoc", "a.txt", "docs"], names.Order(StringComparer.Ordinal));
        Assert.Equal("Plan.protondoc", (await client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~plan"), Cancel)).Name);
    }

    [Fact]
    public async Task ARenamedPlaceholderReachesProtonWithoutItsExtension()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", Root, "Plan", Doc));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = NodeInfo<string>.File().WithId("vol~plan").WithParentId(Root).WithName("Plan.protondoc").WithRevisionId("vol~plan~r1");

        await client.MoveAsync(seen, NodeInfo<string>.File().WithParentId(Root).WithName("Roadmap.protondoc"), Cancel);

        Assert.Contains($"move vol~plan from {Root}/Plan to {Root}/Roadmap", drive.Changes);
    }

    [Fact]
    public async Task AChangeToAProtonNativeDocumentCarriesItsLocalName()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", "vol~docs", "Plan", Doc));
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~plan", "vol~docs"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entry = Assert.Single(Assert.Single(batches).Entries);
        Assert.Equal(("Plan.protondoc", "docs/Plan.protondoc"), (entry.Name, entry.Path));
    }

    [Fact]
    public async Task TheInspectorFindsAProtonNativeDocumentByItsLocalName()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", "vol~docs", "Plan", Doc));
        var inspector = new DriveInspector(drive, Root, new AttemptScope());

        Assert.Equal(RemoteLookupKind.Live, (await inspector.FindChildAsync("vol~docs", "Plan.protondoc", Cancel)).Kind);
        Assert.Contains("Plan.protondoc", (await inspector.ChildrenByNameAsync("vol~docs", Cancel)).Children!.Keys);
        Assert.Equal("Plan.protondoc", (await inspector.GetNodeAsync("vol~plan", Cancel)).Node!.Name);
    }

    /// <summary>
    /// Bytes written into a placeholder are not a revision of the document: the revision is refused as a read-only file
    /// before Proton is asked, and the document keeps its revision.
    /// </summary>
    [Fact]
    public async Task ARevisionOfAProtonNativeDocumentIsRefusedBeforeProtonIsAsked()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", Root, "Plan", Doc));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = NodeInfo<string>.File().WithId("vol~plan").WithParentId(Root).WithName("Plan.protondoc").WithRevisionId("vol~plan~r1");

        var refused = await Fails(() => client.CreateRevisionAsync(seen, 12, DateTime.UtcNow, null, null!, null!, null, Cancel));

        Assert.Equal(FileSystemErrorCode.ReadOnlyFile, refused.ErrorCode);
        Assert.Equal("vol~plan~r1", (await drive.GetAsync("vol~plan", Cancel))!.Revision!.Uid);
    }

    /// <summary>
    /// A placeholder written back to empty is the document as every client holds it: the empty revision sends nothing and
    /// reports the document at the revision it already has.
    /// </summary>
    [Fact]
    public async Task AnEmptyRevisionOfAProtonNativeDocumentSendsNothingAndLeavesItAsItIs()
    {
        var drive = Tree();
        drive.Add(Native("vol~plan", Root, "Plan", Doc));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = NodeInfo<string>.File().WithId("vol~plan").WithParentId(Root).WithName("Plan.protondoc").WithRevisionId("vol~plan~r1");

        await using var revision = await client.CreateRevisionAsync(seen, 0, DateTime.UtcNow, null, null!, null!, null, Cancel);
        var result = await revision.FinishAsync(FileContentChecksum.Empty, Cancel);

        Assert.False(revision.ImmediateHydrationRequired);
        Assert.Equal(("vol~plan", "vol~plan~r1", "Plan.protondoc", 0L), (result.Id, result.RevisionId, result.Name, result.Size));
        Assert.Empty(drive.Uploads);
        Assert.Equal("vol~plan~r1", (await drive.GetAsync("vol~plan", Cancel))!.Revision!.Uid);
    }

    [Fact]
    public void ALongNameIsShortenedToKeepItsNativeExtension()
    {
        var node = Native("vol~long", Root, new string('n', 255), Doc);

        Assert.Equal(new string('n', 245) + ".protondoc", node.LocalName);
        Assert.Equal("Plain.txt", (node with { MediaType = "text/plain", Name = "Plain.txt" }).LocalName);
    }

    /// <summary>
    /// A long name is fitted by the bytes ext4 counts, not by characters: a name of characters of one, three or four
    /// bytes in UTF-8, just below, at and above 255 bytes with its extension, keeps every whole character that fits and
    /// splits none, and every local name is one ext4 holds.
    /// </summary>
    [Theory]
    [InlineData("n", 1)]
    [InlineData("文", 3)]
    [InlineData("😀", 4)]
    public void ALongNameIsFittedByTheBytesItTakes(string character, int bytes)
    {
        var room = 255 - ".protondoc".Length;
        foreach (var total in new[] { room - bytes, room, room + bytes, 255 + bytes })
        {
            var name = string.Concat(Enumerable.Repeat(character, total / bytes));
            var local = Native("vol~long", Root, name, Doc).LocalName!;
            var kept = local[..^".protondoc".Length];

            Assert.EndsWith(".protondoc", local, StringComparison.Ordinal);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(local) <= 255, $"{System.Text.Encoding.UTF8.GetByteCount(local)} bytes");
            Assert.Equal(Math.Min(total / bytes, room / bytes), kept.Length / character.Length);
            Assert.Equal(name[..kept.Length], kept);
            Assert.Equal(local, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(local)));
        }
    }

    /// <summary>
    /// Two documents in one folder whose names shorten to one local name are refused by the listing, which names the
    /// clash, rather than one standing for both.
    /// </summary>
    [Fact]
    public async Task TwoDocumentsShortenedToOneNameAreRefusedTogether()
    {
        var stem = string.Concat(Enumerable.Repeat("文", 81));
        var drive = Tree();
        drive.Add(Native("vol~one", Root, stem + "一", Doc));
        drive.Add(Native("vol~two", Root, stem + "二", Doc));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var refusal = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () =>
        {
            await foreach (var _ in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel))
            {
            }
        });

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, refusal.ErrorCode);
        Assert.Contains("two items with the same name", refusal.Message, StringComparison.Ordinal);
    }

    private static DriveNode Native(string uid, string parent, string name, string mediaType) =>
        new DriveNode(uid, parent, name, IsFolder: false, IsTrashed: false, new DriveRevision($"{uid}~r1", null, 0, null, null)) { MediaType = mediaType };
}
