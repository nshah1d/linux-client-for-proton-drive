using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using DriveLinux.Testing;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Nodes.Download;
using Proton.Drive.Sdk.Nodes.Upload;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Sdk.Api;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The remote adapter's reads and the inspector's lookups against a Drive held in plain records, with the synthetic
/// remote's behaviour as the contract: the root answered from its identity, identity-only addressing, revisions as the
/// change signal, faithful listings or none, the SDK's failures as the contract's codes, and deletions confirmed only on
/// what Proton states.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private const string Root = "vol~root";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static RootInfo<string> RootInfo => new(7, 1, Root) { IsEnabled = true };

    [Fact]
    public async Task RootIsAnsweredFromItsIdentityWithoutAskingTheDrive()
    {
        var drive = new FakeDrive();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var info = await client.GetInfoAsync(NodeInfo<string>.Directory().WithId(Root), Cancel);
        var listed = await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Empty(), Cancel));

        Assert.Equal((Root, true), (info.Id, info.IsDirectory()));
        Assert.Equal(Root, Assert.Single(listed).Id);
        Assert.Equal(7, listed[0].Root!.Id);
        Assert.Equal(0, drive.Reads);
    }

    /// <summary>A file is listed with its revision as the change signal, its claimed size and no modification time; a folder with neither, and children in Trash are left out.</summary>
    [Fact]
    public async Task ListingCarriesRevisionsAndLeavesOutTrash()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~a", Root, "a.txt", "vol~a~r1", 11),
            Folder("vol~d", Root, "docs"),
            File("vol~t", Root, "gone.txt", "vol~t~r1", 3) with { IsTrashed = true });
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var listed = await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root).WithRoot(RootInfo), Cancel));

        Assert.Equal(["a.txt", "docs"], listed.Select(node => node.Name));
        var file = listed[0];
        Assert.Equal(("vol~a", Root, "vol~a~r1", 11L, default(DateTime), false), (file.Id, file.ParentId, file.RevisionId, file.Size, file.LastWriteTimeUtc, file.IsDirectory()));
        var folder = listed[1];
        Assert.Equal((true, null, default(DateTime)), (folder.IsDirectory(), folder.RevisionId, folder.LastWriteTimeUtc));
        Assert.All(listed, node => Assert.Equal(7, node.Root!.Id));
    }

    /// <summary>A node that is neither a file nor a folder is listed as a file with no revision and no size, so a read of it fails on its own rather than the listing.</summary>
    [Fact]
    public async Task NodeOfAnotherKindIsListedWithoutARevision()
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"), new DriveNode("vol~doc", Root, "notes.protondoc", IsFolder: false, IsTrashed: false, Revision: null));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var listed = Assert.Single(await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel)));

        Assert.Equal(("notes.protondoc", false, null, -1L), (listed.Name, listed.IsDirectory(), listed.RevisionId, listed.Size));
    }

    /// <summary>
    /// A file whose uploader claimed no size is listed with the size Proton stores, and read at the size the engine holds
    /// for it, which is that stored size, so its bytes are delivered rather than refused as changed.
    /// </summary>
    [Fact]
    public async Task AFileWhoseUploaderClaimedNoSizeIsReadAtItsStoredSize()
    {
        var content = "unclaimed"u8.ToArray();
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~n", Root, "n.bin", "vol~n~r1", 0) with { Revision = new DriveRevision("vol~n~r1", null, 612, null, null) });
        drive.Content["vol~n~r1"] = content;
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var listed = Assert.Single(await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel)));

        // The size the engine holds for a listed file: the claimed size, or else the stored size, or else 0.
        var held = listed.Size >= 0 ? listed.Size : listed.SizeOnStorage ?? 0;
        Assert.Equal((-1L, (long?)612, 612L), (listed.Size, listed.SizeOnStorage, held));
        await using var source = await client.OpenFileForReadingAsync(
            NodeInfo<string>.File().WithId(listed.Id).WithParentId(listed.ParentId).WithName(listed.Name).WithRevisionId(listed.RevisionId).WithSize(held),
            Cancel);
        var copy = new MemoryStream();
        await source.CopyContentToAsync(copy, Cancel);

        Assert.Equal(content, copy.ToArray());
    }

    /// <summary>
    /// A listing Proton answers inconsistently fails whole and lists nothing: a child twice, a child of another folder, two
    /// children with one name, or pages that repeat without end, each of which would hand the engine a tree Proton does not hold.
    /// </summary>
    [Theory]
    [InlineData("repeated")]
    [InlineData("foreign")]
    [InlineData("same name")]
    [InlineData("endless")]
    public async Task AListingProtonAnswersInconsistentlyFailsWhole(string misbehaviour)
    {
        var a = File("vol~a", Root, "a.txt", "vol~a~r1", 1);
        var drive = new FakeDrive(Folder(Root, null, "Synced"), a, Folder("vol~o", "vol~elsewhere", "other"))
        {
            Listing = _ => misbehaviour switch
            {
                "repeated" => [a, a],
                "foreign" => [a, File("vol~f", "vol~elsewhere", "f.txt", "vol~f~r1", 1)],
                "same name" => [a, File("vol~b", Root, "a.txt", "vol~b~r1", 1)],
                _ => Endless(a),
            },
        };
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = new List<NodeInfo<string>>();

        var error = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () =>
        {
            await foreach (var node in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel))
            {
                seen.Add(node);
            }
        });

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
        Assert.Empty(seen);

        static IEnumerable<DriveNode> Endless(DriveNode page)
        {
            while (true)
            {
                yield return page;
            }
        }
    }

    /// <summary>A child whose name cannot be decrypted fails the whole listing and nothing is listed, because a missing child would read as a deletion.</summary>
    [Fact]
    public async Task UndecryptableChildFailsTheWholeListing()
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"), File("vol~a", Root, "a.txt", "vol~a~r1", 1), File("vol~x", Root, null, "vol~x~r1", 1));
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = new List<NodeInfo<string>>();

        var error = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () =>
        {
            await foreach (var node in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root), Cancel))
            {
                seen.Add(node);
            }
        });

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task MissingTrashedOrUnaddressedObjectsAreRefusedWithTheContractsCodes()
    {
        var drive = new FakeDrive(File("vol~a", Root, "a.txt", "vol~a~r1", 1), File("vol~t", Root, "t.txt", "vol~t~r1", 1) with { IsTrashed = true });
        var client = new RemoteFileSystemClient(drive, RootInfo);

        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~missing"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~t"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.PathBasedAccessNotSupported, (await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithPath("a.txt").WithName("a.txt"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId("vol~a"), Cancel)))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Fails(() => ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId("vol~missing"), Cancel)))).ErrorCode);
    }

    public static TheoryData<string, FileSystemErrorCode> SdkFailures => new()
    {
        { "node-not-found", FileSystemErrorCode.ObjectNotFound },
        { "same-name", FileSystemErrorCode.DuplicateName },
        { "api-does-not-exist", FileSystemErrorCode.ObjectNotFound },
        { "api-already-exists", FileSystemErrorCode.DuplicateName },
        { "api-quota", FileSystemErrorCode.FreeSpaceExceeded },
        { "api-too-many-children", FileSystemErrorCode.TooManyChildren },
        { "api-server", FileSystemErrorCode.ServerError },
        { "too-many-requests", FileSystemErrorCode.RateLimited },
        { "connection", FileSystemErrorCode.NetworkError },
        { "socket", FileSystemErrorCode.NetworkError },
        { "timeout", FileSystemErrorCode.TimedOut },
        { "http-timeout", FileSystemErrorCode.TimedOut },
        { "integrity", FileSystemErrorCode.IntegrityFailure },
        { "other", FileSystemErrorCode.Unknown },
    };

    /// <summary>Every failure the SDK raises reaches the engine as the contract's code for it.</summary>
    [Theory]
    [MemberData(nameof(SdkFailures))]
    public async Task SdkFailuresReachTheEngineAsContractCodes(string failure, FileSystemErrorCode expected)
    {
        var drive = new FakeDrive { Failure = Failure(failure) };
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var error = await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~a"), Cancel));

        Assert.Equal(expected, error.ErrorCode);
        Assert.Equal("vol~a", error.ObjectId);
    }

    /// <summary>A cancellation is never turned into a remote failure.</summary>
    [Fact]
    public async Task CancellationIsNeverMapped()
    {
        var drive = new FakeDrive { Failure = new OperationCanceledException() };
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~a"), Cancel));
    }

    /// <summary>A node is live or in Trash with its claimed digest and attempt identifier; it is absent only while the root reads back, and otherwise nothing is confirmed.</summary>
    [Fact]
    public async Task InspectorConfirmsDeletionOnlyOnWhatProtonStates()
    {
        var sha1 = new byte[20];
        sha1[0] = 7;
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~a", Root, "a.txt", "vol~a~r1", 5) with { Revision = new DriveRevision("vol~a~r1", 5, 600, sha1, "attempt-1", Sha1Verified: true) },
            File("vol~t", Root, "t.txt", "vol~t~r1", 2) with { IsTrashed = true });
        var inspector = new DriveInspector(drive, Root, new AttemptScope());

        var live = await inspector.GetNodeAsync("vol~a", Cancel);
        Assert.Equal(RemoteLookupKind.Live, live.Kind);
        Assert.Equal(("a.txt", 5L, "attempt-1", (byte)7), (live.Node!.Name, live.Node.Size, live.Node.AttemptId, live.Node.ClaimedSha1!.Value.Span[0]));
        Assert.Equal(RemoteLookupKind.Trashed, (await inspector.GetNodeAsync("vol~t", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Absent, (await inspector.GetNodeAsync("vol~gone", Cancel)).Kind);

        drive.Remove(Root);
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.GetNodeAsync("vol~gone", Cancel)).Kind);

        var failing = new DriveInspector(new FakeDrive { Failure = new HttpRequestException("down", null, HttpStatusCode.BadGateway) }, Root, new AttemptScope());
        Assert.Equal(RemoteLookupKind.Unreadable, (await failing.GetNodeAsync("vol~a", Cancel)).Kind);
    }

    /// <summary>A child is found by exact name; an absent name is absent only under a live parent, and an undecryptable sibling leaves the lookup unproved.</summary>
    [Fact]
    public async Task InspectorFindsChildrenByNameOnlyWhereItCanSeeThemAll()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~a", Root, "a.txt", "vol~a~r1", 1),
            File("vol~b", Root, "B.txt", "vol~b~r1", 1),
            File("vol~old", Root, "old.txt", "vol~old~r1", 1) with { IsTrashed = true });
        var inspector = new DriveInspector(drive, Root, new AttemptScope());

        var found = await inspector.FindChildAsync(Root, "a.txt", Cancel);
        Assert.Equal((RemoteLookupKind.Live, "vol~a"), (found.Kind, found.Node!.Id));
        Assert.Equal(RemoteLookupKind.Absent, (await inspector.FindChildAsync(Root, "b.txt", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Absent, (await inspector.FindChildAsync(Root, "old.txt", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.FindChildAsync("vol~missing", "a.txt", Cancel)).Kind);

        drive.Add(File("vol~x", Root, null, "vol~x~r1", 1));
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.FindChildAsync(Root, "c.txt", Cancel)).Kind);
    }

    /// <summary>An attempt identifier is visible on the flow that began it, to its continuations, and nowhere once it ends.</summary>
    [Fact]
    public async Task AttemptScopeFollowsTheFlowThatBeganIt()
    {
        var scope = new AttemptScope();
        string? inside;
        string? elsewhere = "unset";
        using (scope.Begin("attempt-9"))
        {
            await Task.Yield();
            inside = scope.Current;
            await Task.Run(() => { }, Cancel);
        }

        await Task.Run(() => elsewhere = scope.Current, Cancel);

        Assert.Equal("attempt-9", inside);
        Assert.Null(scope.Current);
        Assert.Null(elsewhere);
    }

    [Fact]
    public async Task FoldersAreCreatedBeneathTheRootOnly()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var top = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithName("new"), Cancel);
        var inner = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId("vol~docs").WithName("inner"), Cancel);

        Assert.Equal((Root, "new"), (top.ParentId, top.Name));
        Assert.Equal(("vol~docs", "inner"), (inner.ParentId, inner.Name));
        Assert.Equal([$"create {Root} new", "create vol~docs inner"], drive.Changes);
    }

    /// <summary>A folder is never created outside the root, under a file or under a taken name, and a refusal changes nothing.</summary>
    [Fact]
    public async Task FolderCreationIsRefusedOutsideTheRootUnderAFileOrOnATakenName()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId("vol~outside").WithName("x"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId("vol~a").WithName("x"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.DuplicateName, (await Fails(() => client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithName("docs"), Cancel))).ErrorCode);
        Assert.Empty(drive.Changes);
    }

    /// <summary>A rename is a move to the current parent; a move goes to another folder beneath the root.</summary>
    [Fact]
    public async Task RenamesAndMovesStayBeneathTheRoot()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await client.MoveAsync(Seen("vol~a"), NodeInfo<string>.File().WithName("renamed.txt"), Cancel);
        await client.MoveAsync(Seen("vol~a").WithName("renamed.txt"), NodeInfo<string>.File().WithParentId("vol~docs").WithName("renamed.txt"), Cancel);

        Assert.Equal([$"move vol~a from {Root}/a.txt to {Root}/renamed.txt", $"move vol~a from {Root}/renamed.txt to vol~docs/renamed.txt"], drive.Changes);
    }

    /// <summary>The root itself, a destination outside the root and a folder moved into its own subtree are refused, and nothing changes.</summary>
    [Fact]
    public async Task MovesThatWouldLeaveTheRootAreRefused()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.MoveAsync(NodeInfo<string>.Directory().WithId(Root), NodeInfo<string>.Directory().WithName("x"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.MoveAsync(Seen("vol~a"), NodeInfo<string>.File().WithParentId("vol~outside").WithName("a.txt"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.MoveAsync(Seen("vol~docs"), NodeInfo<string>.Directory().WithParentId("vol~deep").WithName("docs"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.DeleteAsync(Seen("vol~stray"), Cancel))).ErrorCode);
        Assert.Empty(drive.Changes);
    }

    public static TheoryData<string> StaleExpectations => new() { "parent", "name", "revision", "size", "kind" };

    /// <summary>An object that changed since the engine last saw it in any one respect, all others matching, is neither moved nor trashed.</summary>
    [Theory]
    [MemberData(nameof(StaleExpectations))]
    public async Task StaleExpectationsAreMismatchesAndChangeNothing(string stale)
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);
        var seen = stale switch
        {
            "parent" => Seen("vol~a").WithParentId("vol~docs"),
            "name" => Seen("vol~a").WithName("old.txt"),
            "revision" => Seen("vol~a").WithRevisionId("vol~a~r0"),
            "size" => Seen("vol~a").WithSize(99),
            _ => NodeInfo<string>.Directory().WithId("vol~a").WithParentId(Root).WithName("a.txt").WithRevisionId("vol~a~r1").WithSize(4),
        };

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.MoveAsync(seen, NodeInfo<string>.File().WithName("b.txt"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.DeleteAsync(seen, Cancel))).ErrorCode);
        Assert.Empty(drive.Changes);
    }

    /// <summary>Removal moves the object into Trash; permanent and per-revision deletion are refused without touching the Drive.</summary>
    [Fact]
    public async Task RemovalIsIntoTrashAndNothingIsDeletedForGood()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await client.DeleteAsync(Seen("vol~a"), Cancel);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.DeletePermanentlyAsync(Seen("vol~deep"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.DeleteRevisionAsync(Seen("vol~deep"), Cancel))).ErrorCode);

        Assert.Equal(["trash vol~a"], drive.Changes);
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~a"), Cancel))).ErrorCode);
    }

    /// <summary>
    /// Proton marks only the folder moved to Trash, so a node beneath it is reported in Trash by its ancestry, with its
    /// details, a name is never looked up inside it, and a root beneath a trashed folder confirms no absence.
    /// </summary>
    [Fact]
    public async Task NodeBeneathAFolderInTrashIsReportedInTrash()
    {
        var drive = Tree();
        var inspector = new DriveInspector(drive, Root, new AttemptScope());
        Assert.Equal(RemoteLookupKind.Live, (await inspector.GetNodeAsync("vol~d", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Live, (await inspector.FindChildAsync("vol~deep", "d.txt", Cancel)).Kind);

        await drive.TrashAsync("vol~docs", Cancel);

        var beneath = await inspector.GetNodeAsync("vol~d", Cancel);
        Assert.Equal((RemoteLookupKind.Trashed, "d.txt"), (beneath.Kind, beneath.Node!.Name));
        Assert.Equal(RemoteLookupKind.Trashed, (await inspector.GetNodeAsync("vol~deep", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Live, (await inspector.GetNodeAsync("vol~a", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.FindChildAsync("vol~deep", "d.txt", Cancel)).Kind);

        var nested = new DriveInspector(drive, "vol~deep", new AttemptScope());
        Assert.Equal(RemoteLookupKind.Unreadable, (await nested.GetNodeAsync("vol~gone", Cancel)).Kind);
    }

    /// <summary>A node whose parents cannot all be read, or whose parents never end, is neither live nor in Trash.</summary>
    [Fact]
    public async Task NodeWhoseAncestryCannotBeReadConfirmsNothing()
    {
        var drive = Tree();
        drive.Add(Folder("vol~loop-a", "vol~loop-b", "a"));
        drive.Add(Folder("vol~loop-b", "vol~loop-a", "b"));
        drive.Add(File("vol~looped", "vol~loop-a", "looped.txt", "vol~looped~r1", 1));
        var inspector = new DriveInspector(drive, Root, new AttemptScope());

        var stray = await inspector.GetNodeAsync("vol~stray", Cancel);
        Assert.Equal((RemoteLookupKind.Unreadable, null), (stray.Kind, stray.Node));
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.GetNodeAsync("vol~looped", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.FindChildAsync("vol~outside", "stray.txt", Cancel)).Kind);
    }

    /// <summary>
    /// The contents of a folder in Trash are read by identity, live or trashed, because Proton refuses to list them; an
    /// identity Proton does not hold is left out, nothing is read for no identities, and a failed read throws.
    /// </summary>
    [Fact]
    public async Task NodesAreReadByIdentityInsideTrash()
    {
        var drive = Tree();
        var inspector = new DriveInspector(drive, Root, new AttemptScope());
        await drive.TrashAsync("vol~docs", Cancel);
        var before = drive.Reads;

        var held = await inspector.NodesAsync(["vol~d", "vol~deep", "vol~docs", "vol~never"], Cancel);

        Assert.Equal(["vol~d", "vol~deep", "vol~docs"], held.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("d.txt", false), (held["vol~d"].Name, held["vol~d"].IsDirectory));
        Assert.Equal(before + 1, drive.Reads);
        Assert.Empty(await inspector.NodesAsync([], Cancel));
        Assert.Equal(before + 1, drive.Reads);

        var failing = new DriveInspector(new FakeDrive { Failure = new HttpRequestException("down", null, HttpStatusCode.BadGateway) }, Root, new AttemptScope());
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.NodesAsync(["vol~d"], Cancel));
    }

    /// <summary>The root's Trash lists the trashed objects whose parents lead to the root, with the paths they had, and nothing from outside it.</summary>
    [Fact]
    public async Task TrashListsOnlyTheRootsTrashedObjectsWithTheirPaths()
    {
        var drive = Tree();
        drive.Add(File("vol~w", "vol~outside", "outside.txt", "vol~w~r1", 1));
        await drive.TrashAsync("vol~deep", Cancel);
        await drive.TrashAsync("vol~a", Cancel);
        await drive.TrashAsync("vol~w", Cancel);

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Equal(["a.txt", "docs/deep"], listed.Select(trashed => trashed.Path));
        Assert.Equal(("vol~docs", "deep", true), (listed[1].ParentId, listed[1].Name, listed[1].IsDirectory));
    }

    /// <summary>
    /// A Trash enumeration that still names a restored object, and a batched read that answers with an object nobody asked
    /// for, list neither: everything a purge plan, its ticket and the permanent deletion are made from was asked for and
    /// reads as trashed in the same answer.
    /// </summary>
    [Fact]
    public async Task TrashListsOnlyObjectsItAskedForThatStillReadAsTrashed()
    {
        var drive = Tree();
        await drive.TrashAsync("vol~a", Cancel);
        drive.StaleTrash = ["vol~docs"];
        drive.ExtraBatchAnswer = _ => [File("vol~x", Root, "x.txt", "vol~x~r1", 1) with { IsTrashed = true }];

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Equal(["a.txt"], listed.Select(trashed => trashed.Path));
    }

    /// <summary>
    /// Forty trashed files, each beneath its own four folders, are placed by reading the folders a level at a time, so the
    /// listing's reads follow the depth of the tree rather than its 160 folders, and an object whose folders lead outside
    /// the root is still left out.
    /// </summary>
    [Fact]
    public async Task TrashReadsTheFoldersAboveItsObjectsALevelAtATime()
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"), Folder("vol~elsewhere", null, "elsewhere"));
        for (var branch = 0; branch < 40; branch++)
        {
            var parent = Root;
            for (var level = 0; level < 4; level++)
            {
                drive.Add(Folder($"vol~b{branch}-{level}", parent, $"b{branch}-{level}"));
                parent = $"vol~b{branch}-{level}";
            }

            drive.Add(File($"vol~t{branch}", parent, "gone.txt", $"vol~t{branch}~r1", 1) with { IsTrashed = true });
        }

        drive.Add(File("vol~out", "vol~elsewhere", "out.txt", "vol~out~r1", 1) with { IsTrashed = true });

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Equal(40, listed.Count);
        Assert.All(listed, trashed => Assert.Matches(@"^b(\d+)-0/b\1-1/b\1-2/b\1-3/gone\.txt$", trashed.Path!));
        Assert.InRange(drive.Reads, 1, 7);
    }

    /// <summary>
    /// A folder above a trashed object that the batched read leaves out is read on its own, so the object is placed as a
    /// lookup of that folder places it rather than dropped as though the folder were gone.
    /// </summary>
    [Fact]
    public async Task TrashReadsAloneAFolderItsBatchLeftOut()
    {
        var drive = Tree();
        await drive.TrashAsync("vol~d", Cancel);
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~deep" };

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Equal(["docs/deep/d.txt"], listed.Select(trashed => trashed.Path));
    }

    /// <summary>The service's driver paces every root's listings by the machine's pressure, at the service's own thresholds.</summary>
    [Fact]
    public async Task TheServiceDriverPacesListingsByTheMachinesPressure()
    {
        using var place = new Place();
        Directory.CreateDirectory(place.State);
        using var registry = new RootRegistry(Path.Combine(place.State, "registry.sqlite"));
        await using var driver = ServiceDriver.Create(place.State, registry, Tree());

        Assert.NotNull(driver.ListingGate);
        Assert.Equal(ServiceDriver.ListingPacing, driver.ListingGate.Pacer.Options);
        Assert.Equal(ServiceDriver.ListingsPerPace, driver.ListingGate.Every);
        Assert.Equal("/proc/pressure", driver.ListingGate.Pacer.Options.PressureDirectory);
    }

    /// <summary>How many files the service's roots may hold follows the memory it was given, never a number of the service's own.</summary>
    [Fact]
    public async Task TheServiceDriverBoundsARootOnlyByTheMachine()
    {
        using var place = new Place();
        Directory.CreateDirectory(place.State);
        using var registry = new RootRegistry(Path.Combine(place.State, "registry.sqlite"));
        await using var driver = ServiceDriver.Create(place.State, registry, Tree());

        Assert.Equal(ServiceDriver.SupportedFilesWithin(MemoryCeiling.Read() ?? MemoryCeiling.HalfOfTheMachine()), driver.SupportedFiles);
    }

    /// <summary>Permanent removal reaches only objects in Trash, exactly those named.</summary>
    [Fact]
    public async Task PermanentRemovalReachesOnlyObjectsInTrash()
    {
        var drive = Tree();
        await drive.TrashAsync("vol~a", Cancel);
        var trash = new RemoteTrash(drive, Root);

        await trash.DeleteForGoodAsync(["vol~a"], Cancel);
        await Assert.ThrowsAsync<InvalidOperationException>(() => trash.DeleteForGoodAsync(["vol~docs"], Cancel));

        Assert.Equal(["vol~a"], drive.Purged);
    }

    /// <summary>A claimed SHA-1 that Proton does not hold verified is presented as none, so it can never prove a local copy held.</summary>
    [Fact]
    public async Task UnverifiedDigestIsPresentedAsNone()
    {
        var sha1 = new byte[20];
        sha1[0] = 9;
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~v", Root, "v.txt", "vol~v~r1", 3) with { Revision = new DriveRevision("vol~v~r1", 3, 600, sha1, null, Sha1Verified: true) },
            File("vol~u", Root, "u.txt", "vol~u~r1", 3) with { Revision = new DriveRevision("vol~u~r1", 3, 600, sha1, null, Sha1Verified: false) });
        var inspector = new DriveInspector(drive, Root, new AttemptScope());

        Assert.Equal((byte)9, (await inspector.GetNodeAsync("vol~v", Cancel)).Node!.ClaimedSha1!.Value.Span[0]);
        Assert.Null((await inspector.GetNodeAsync("vol~u", Cancel)).Node!.ClaimedSha1);
        Assert.Null((await inspector.NodesAsync(["vol~u"], Cancel))["vol~u"].ClaimedSha1);
    }

    /// <summary>
    /// A new file is uploaded beneath the root with the attempt identifier that was current when it was opened, even
    /// though its content is written later, its modification time claimed, its media type chosen by name, and its
    /// result naming the committed node and revision with no modification time.
    /// </summary>
    [Fact]
    public async Task UploadSignsTheAttemptItWasOpenedUnder()
    {
        using var place = new Place();
        var registry = Path.Combine(place.Container, "mime.types");
        await System.IO.File.WriteAllTextAsync(registry, "image/jpeg jpeg jpg\n", Cancel);
        var drive = Tree();
        var scope = new AttemptScope();
        var client = new RemoteFileSystemClient(drive, RootInfo, scope, new MediaTypes(registry));
        var content = "photo bytes"u8.ToArray();
        var time = new DateTime(2026, 10, 1, 9, 30, 0, DateTimeKind.Utc);

        IDestinationRevision<string> destination;
        using (scope.Begin("attempt-1"))
        {
            destination = await client.CreateFileAsync(NodeInfo<string>.File().WithParentId("vol~docs").WithName("photo.jpg").WithSize(content.Length).WithLastWriteTimeUtc(time), null, null!, null!, null, Cancel);
        }

        await using (destination)
        {
            await destination.WriteContentAsync(new MemoryStream(content), new FileContentChecksum { Sha1 = Sha1.Of(content) }, Cancel);
            var info = await destination.FinishAsync(FileContentChecksum.Empty, Cancel);

            var uploaded = drive.Uploads.Single();
            Assert.Equal(("vol~docs", "photo.jpg", "image/jpeg", "attempt-1", time), (uploaded.Parent, uploaded.Name, uploaded.MediaType, uploaded.AttemptId, uploaded.Time));
            Assert.Equal((uploaded.NodeUid, uploaded.RevisionUid, (long)content.Length, default(DateTime)), (info.Id, info.RevisionId, info.Size, info.LastWriteTimeUtc));
            Assert.Equal(content, drive.Content[uploaded.RevisionUid!]);
        }
    }

    /// <summary>Content whose digest differs from the one the engine expects is refused as an integrity failure.</summary>
    [Fact]
    public async Task UploadDifferingFromItsExpectedDigestIsAnIntegrityFailure()
    {
        var drive = Tree();
        var client = new RemoteFileSystemClient(drive, RootInfo);
        await using var destination = await client.CreateFileAsync(NodeInfo<string>.File().WithName("x.bin").WithSize(3), null, null!, null!, null, Cancel);

        var error = await Fails(() => destination.WriteContentAsync(new MemoryStream([1, 2, 3]), new FileContentChecksum { Sha1 = new byte[20] }, Cancel));

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
        Assert.Empty(drive.Uploads);
    }

    /// <summary>
    /// A revision is opened on the revision the engine last saw, signed with the attempt current when it was opened, and
    /// refused without opening when that revision is no longer active.
    /// </summary>
    [Fact]
    public async Task RevisionIsOpenedOnlyOnTheRevisionLastSeen()
    {
        var drive = Tree();
        var scope = new AttemptScope();
        var client = new RemoteFileSystemClient(drive, RootInfo, scope);

        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.CreateRevisionAsync(Seen("vol~a").WithRevisionId("vol~a~r0"), 2, DateTime.UtcNow, null, null!, null!, null, Cancel))).ErrorCode);
        Assert.Empty(drive.Uploads);

        IDestinationRevision<string> destination;
        using (scope.Begin("attempt-r"))
        {
            destination = await client.CreateRevisionAsync(Seen("vol~a"), 2, DateTime.UtcNow, null, null!, null!, null, Cancel);
        }

        await using (destination)
        {
            await destination.WriteContentAsync(new MemoryStream([7, 7]), FileContentChecksum.Empty, Cancel);

            Assert.Equal(("vol~a~r1", "vol~a", "attempt-r"), (drive.Uploads.Single().OnRevision, destination.FileInfo.Id, drive.Uploads.Single().AttemptId));
            Assert.NotEqual("vol~a~r1", destination.FileInfo.RevisionId);
        }
    }

    /// <summary>A download delivers the active revision's bytes with its claimed size, modification time and verified digest.</summary>
    [Fact]
    public async Task DownloadDeliversTheRevisionWithItsClaims()
    {
        var content = "hello"u8.ToArray();
        var time = new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~h", Root, "h.txt", "vol~h~r1", 5) with { Revision = new DriveRevision("vol~h~r1", 5, 600, Sha1.Of(content), null, time.AddDays(-1), time, Sha1Verified: true) });
        drive.Content["vol~h~r1"] = content;
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await using var source = await client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~h").WithRevisionId("vol~h~r1"), Cancel);
        var copy = new MemoryStream();
        await source.CopyContentToAsync(copy, Cancel);
        var checksum = await source.GetContentChecksumAsync(Cancel);

        Assert.Equal(content, copy.ToArray());
        Assert.Equal((5L, time, true), (source.Size, ((IFileMetadataProvider)source).LastWriteTimeUtc, checksum.Sha1Verified));
        Assert.Equal(Sha1.Of(content), checksum.Sha1!.Value.ToArray());
    }

    /// <summary>A revision whose digest Proton does not hold verified is downloaded with its digest marked unverified.</summary>
    [Fact]
    public async Task DownloadOfAnUnverifiedDigestSaysSo()
    {
        var content = "plain"u8.ToArray();
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~u", Root, "u.txt", "vol~u~r1", 5) with { Revision = new DriveRevision("vol~u~r1", 5, 600, Sha1.Of(content), null, DateTime.UtcNow, null, Sha1Verified: false) });
        drive.Content["vol~u~r1"] = content;
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await using var source = await client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~u").WithRevisionId("vol~u~r1"), Cancel);
        var checksum = await source.GetContentChecksumAsync(Cancel);

        Assert.False(checksum.Sha1Verified);
        Assert.Equal(Sha1.Of(content), checksum.Sha1!.Value.ToArray());
    }

    /// <summary>
    /// A folder's creation is taken only when Proton holds a live folder where and as it was asked for: an answer naming a
    /// node that does not exist, a file, or a folder elsewhere or of another name is an integrity failure, so no local folder
    /// is mapped onto it.
    /// </summary>
    [Theory]
    [InlineData("truthful")]
    [InlineData("missing")]
    [InlineData("file")]
    [InlineData("elsewhere")]
    public async Task AFolderCreateIsReadBackBeforeItIsTaken(string answer)
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"), Folder("vol~d", Root, "docs"), File("vol~a", Root, "a.txt", "vol~a~r1", 1))
        {
            CreatedAnswer = made => answer switch
            {
                "missing" => made with { Uid = "vol~nowhere" },
                "file" => made with { Uid = "vol~a" },
                "elsewhere" => made with { Uid = "vol~d" },
                _ => made,
            },
        };
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var create = () => client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(Root).WithName("new"), Cancel);

        if (answer == "truthful")
        {
            Assert.Equal("new", (await create()).Name);
        }
        else
        {
            Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Fails(create)).ErrorCode);
        }
    }

    /// <summary>
    /// A revision whose content signature verifies is not delivered when its bytes do not come to the size it claims; one
    /// whose authorship is not verified has no signed size to hold it to, and is delivered as Proton's checks allow.
    /// </summary>
    [Theory]
    [InlineData(Authorship.Verified, 4, false)]
    [InlineData(Authorship.Verified, 6, false)]
    [InlineData(Authorship.Verified, 5, true)]
    [InlineData(Authorship.Anonymous, 4, true)]
    public async Task ADownloadMustComeToItsSignedSize(Authorship authorship, int length, bool delivered)
    {
        var content = new byte[length];
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~s", Root, "s.txt", "vol~s~r1", 5) with { Revision = new DriveRevision("vol~s~r1", 5, 600, null, null, DateTime.UtcNow, null, ContentAuthorship: authorship) });
        drive.Content["vol~s~r1"] = content;
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await using var source = await client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~s").WithRevisionId("vol~s~r1"), Cancel);

        if (delivered)
        {
            await source.CopyContentToAsync(new MemoryStream(), Cancel);
        }
        else
        {
            Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Fails(() => source.CopyContentToAsync(new MemoryStream(), Cancel))).ErrorCode);
        }
    }

    /// <summary>A download whose content or manifest fails verification is an integrity failure, never good content.</summary>
    [Fact]
    public async Task DownloadFailingVerificationIsAnIntegrityFailure()
    {
        var drive = Tree();
        drive.Content["vol~a~r1"] = [1, 2, 3, 4];
        drive.FailDownloads = true;
        var client = new RemoteFileSystemClient(drive, RootInfo);

        await using var source = await client.OpenFileForReadingAsync(Seen("vol~a"), Cancel);

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Fails(() => source.CopyContentToAsync(new MemoryStream(), Cancel))).ErrorCode);
    }

    /// <summary>Nothing is uploaded outside the root or read from outside it, and a folder or a node without a revision is never read.</summary>
    [Fact]
    public async Task TransfersStayBeneathTheRootAndReadOnlyFiles()
    {
        var drive = Tree();
        drive.Add(new DriveNode("vol~doc", Root, "notes.protondoc", IsFolder: false, IsTrashed: false, Revision: null));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.CreateFileAsync(NodeInfo<string>.File().WithParentId("vol~outside").WithName("x"), null, null!, null!, null, Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Fails(() => client.OpenFileForReadingAsync(Seen("vol~stray"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~docs"), Cancel))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, (await Fails(() => client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~doc"), Cancel))).ErrorCode);
        Assert.Empty(drive.Uploads);
    }

    /// <summary>The overrides win, then the registry's first type for an extension, and anything else is generic bytes.</summary>
    [Fact]
    public async Task MediaTypeIsChosenByOverrideThenRegistryThenGeneric()
    {
        using var place = new Place();
        var registry = Path.Combine(place.Container, "mime.types");
        await System.IO.File.WriteAllTextAsync(registry, "# comment\nimage/jpeg jpeg jpg\nimage/x-other jpg heic\ntext/plain txt\n", Cancel);
        var types = new MediaTypes(registry);

        Assert.Equal("image/jpeg", types.For("Photo.JPG"));
        Assert.Equal("image/heic", types.For("a.heic"));
        Assert.Equal("text/plain", types.For("notes.txt"));
        Assert.Equal(MediaTypes.Generic, types.For("archive.unknownext"));
        Assert.Equal(MediaTypes.Generic, types.For("Makefile"));
        Assert.Equal(MediaTypes.Generic, new MediaTypes(Path.Combine(place.Container, "missing")).For("a.txt"));
    }

    /// <summary>A transfer the SDK pauses is resumed until it completes, at most the set number of times, and its own failure is left to its completion.</summary>
    [Fact]
    public async Task PausedTransfersAreResumedABoundedNumberOfTimes()
    {
        var pausesLeft = 2;
        var resumes = 0;
        await Transfers.ResumeWhilePausedAsync(() => pausesLeft > 0, () => { resumes++; pausesLeft--; }, () => Task.CompletedTask, Cancel, TimeSpan.Zero);
        Assert.Equal(2, resumes);

        var forever = 0;
        await Transfers.ResumeWhilePausedAsync(() => true, () => forever++, () => Task.FromException(new IOException("still failing")), Cancel, TimeSpan.Zero);
        Assert.Equal(Transfers.Resumes + 1, forever);
    }

    /// <summary>
    /// A read that times out or cannot connect is a failed link, and so is any request that cannot
    /// connect or a transfer the link failed under; a change that times out is not, since its answer may have been lost,
    /// and a refusal from Proton never is.
    /// </summary>
    [Fact]
    public async Task LinkFailuresAreCountedOnlyWhereTheyCannotBeLostAnswers()
    {
        var timeout = new TaskCanceledException("timed out", new TimeoutException());
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        Assert.True(LinkWatch.IsLinkFailure(timeout, read: true));
        Assert.False(LinkWatch.IsLinkFailure(timeout, read: false));
        Assert.True(LinkWatch.IsLinkFailure(refused, read: false));
        Assert.True(LinkWatch.IsLinkFailure(new TransferLinkFailedException("stalled", new IOException()), read: false));
        Assert.False(LinkWatch.IsLinkFailure(new NodeNotFoundException("gone"), read: true));
        Assert.False(LinkWatch.IsLinkFailure(new DataIntegrityException("bad"), read: true));
        Assert.True(LinkWatch.IsLinkFailure(CertificateRefused(), read: false));

        var timingOut = new LinkWatch(new FakeDrive { Failure = timeout });
        await Assert.ThrowsAsync<TaskCanceledException>(() => timingOut.GetAsync("vol~d", Cancel));
        Assert.Equal(1, timingOut.Failures);
        await Assert.ThrowsAsync<TaskCanceledException>(() => timingOut.TrashAsync("vol~d", Cancel));
        Assert.Equal(1, timingOut.Failures);
        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
        {
            await foreach (var _ in timingOut.ChildrenAsync(Root, Cancel))
            {
            }
        });
        Assert.Equal(2, timingOut.Failures);

        var unreachable = new LinkWatch(new FakeDrive { Failure = refused });
        await Assert.ThrowsAsync<HttpRequestException>(() => unreachable.TrashAsync("vol~d", Cancel));
        Assert.Equal(1, unreachable.Failures);
    }

    /// <summary>
    /// A batch answer counts only the outcome it gives for the node asked about. An answer that
    /// leaves the node out leaves its outcome unknown and fails, an error for it is raised, another node's error is not
    /// taken for it, and the node repeated in the answer completes the call once.
    /// </summary>
    [Fact]
    public async Task BatchAnswerCountsOnlyTheOutcomeForTheNodeAskedAbout()
    {
        var asked = NodeUid.Parse("vol~asked");
        var other = NodeUid.Parse("vol~other");
        static async IAsyncEnumerable<(NodeUid, Proton.Sdk.Result<Exception>)> Answer(params (NodeUid, Proton.Sdk.Result<Exception>)[] results)
        {
            await Task.Yield();
            foreach (var result in results)
            {
                yield return result;
            }
        }

        await ProtonRemoteDrive.OneOutcomeAsync("vol~asked", Answer((other, new IOException("other")), (asked, Proton.Sdk.Result<Exception>.Success)), Cancel);
        await ProtonRemoteDrive.OneOutcomeAsync("vol~asked", Answer((asked, Proton.Sdk.Result<Exception>.Success), (asked, Proton.Sdk.Result<Exception>.Success)), Cancel);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => ProtonRemoteDrive.OneOutcomeAsync("vol~asked", Answer((other, Proton.Sdk.Result<Exception>.Success)), Cancel));
        Assert.Equal(FileSystemErrorCode.Unknown, RemoteErrors.Map(missing, "vol~asked").ErrorCode);

        var refused = new NodeNotFoundException("gone");
        Assert.Same(refused, await Assert.ThrowsAsync<NodeNotFoundException>(() => ProtonRemoteDrive.OneOutcomeAsync("vol~asked", Answer((asked, refused)), Cancel)));
    }

    /// <summary>
    /// A transfer is given up only after reporting no progress for longer than the limit, progress
    /// keeps it alive however long it runs, and the limit outlasts one storage request's timeout in the SDK.
    /// </summary>
    [Fact]
    public void StallWatchCancelsOnlyAfterTheLimitPassesWithoutProgress()
    {
        var clock = DateTimeOffset.UnixEpoch;
        using var watch = new StallWatch(TimeSpan.FromMinutes(5), () => clock, runTimer: false, Cancel);

        for (var minute = 0; minute < 30; minute++)
        {
            clock += TimeSpan.FromMinutes(4);
            watch.Progressed();
            watch.Check();
        }

        Assert.False(watch.Stalled);
        clock += TimeSpan.FromMinutes(5);
        watch.Check();
        Assert.False(watch.Token.IsCancellationRequested);

        clock += TimeSpan.FromSeconds(1);
        watch.Check();
        Assert.True(watch.Stalled);
        Assert.True(watch.Token.IsCancellationRequested);
        Assert.True(Transfers.StallLimit > TimeSpan.FromSeconds(Transfers.StorageTimeoutSeconds));
    }

    /// <summary>
    /// A transfer that stops making progress, as one over a dead link does, ends as a link failure the
    /// error map gives the network-error code, as does a timeout of a transfer that commits nothing; an upload's timeout
    /// stays a timeout, since its answer may have been lost, and the caller's own cancellation stays a cancellation.
    /// </summary>
    [Fact]
    public async Task StalledTransferEndsAsANetworkFailureAndCancellationStaysCancellation()
    {
        var stalled = await Assert.ThrowsAsync<TransferLinkFailedException>(() => Transfers.WatchedAsync<bool>(
            async watch =>
            {
                await Task.Delay(Timeout.Infinite, watch.Token);
                return true;
            },
            Cancel,
            TimeSpan.FromMilliseconds(300)));
        Assert.Equal(FileSystemErrorCode.NetworkError, RemoteErrors.Map(stalled, "node").ErrorCode);

        var moving = await Transfers.WatchedAsync(
            async watch =>
            {
                for (var step = 0; step < 12; step++)
                {
                    await Task.Delay(100, watch.Token);
                    watch.Progressed();
                }

                return "done";
            },
            Cancel,
            TimeSpan.FromMilliseconds(300));
        Assert.Equal("done", moving);

        var readTimedOut = await Assert.ThrowsAsync<TransferLinkFailedException>(() => Transfers.WatchedAsync<bool>(
            _ => Task.FromException<bool>(new TaskCanceledException("timed out", new TimeoutException())),
            Cancel,
            timeoutIsLinkFailure: true));
        Assert.Equal(FileSystemErrorCode.NetworkError, RemoteErrors.Map(readTimedOut, "node").ErrorCode);
        var writeTimedOut = await Assert.ThrowsAsync<TaskCanceledException>(() => Transfers.WatchedAsync<bool>(
            _ => Task.FromException<bool>(new TaskCanceledException("timed out", new TimeoutException())),
            Cancel));
        Assert.Equal(FileSystemErrorCode.TimedOut, RemoteErrors.Map(writeTimedOut, "node").ErrorCode);
        Assert.True(Transfers.IsTimeout(new InvalidOperationException("wrapped", new Polly.Timeout.TimeoutRejectedException())));

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        caller.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transfers.WatchedAsync<bool>(
            async watch =>
            {
                await Task.Delay(Timeout.Infinite, watch.Token);
                return true;
            },
            caller.Token,
            TimeSpan.FromSeconds(30)));
    }

    /// <summary>The root with a file, and a folder holding a nested folder and file, beside a folder outside the root.</summary>
    private static FakeDrive Tree() => new(
        Folder(Root, null, "Synced"),
        File("vol~a", Root, "a.txt", "vol~a~r1", 4),
        Folder("vol~docs", Root, "docs"),
        Folder("vol~deep", "vol~docs", "deep"),
        File("vol~d", "vol~deep", "d.txt", "vol~d~r1", 2),
        Folder("vol~outside", "vol~elsewhere", "outside"),
        File("vol~stray", "vol~outside", "stray.txt", "vol~stray~r1", 1));

    /// <summary>The object as the engine last saw it: identity, parent, name, revision and size.</summary>
    private static NodeInfo<string> Seen(string uid) => uid switch
    {
        "vol~a" => NodeInfo<string>.File().WithId(uid).WithParentId(Root).WithName("a.txt").WithRevisionId("vol~a~r1").WithSize(4),
        "vol~docs" => NodeInfo<string>.Directory().WithId(uid).WithParentId(Root).WithName("docs"),
        "vol~deep" => NodeInfo<string>.Directory().WithId(uid).WithParentId("vol~docs").WithName("deep"),
        _ => NodeInfo<string>.File().WithId(uid),
    };

    private static DriveNode File(string uid, string parent, string? name, string revision, long size) =>
        new(uid, parent, name, IsFolder: false, IsTrashed: false, new DriveRevision(revision, size, size + 512, null, null));

    private static DriveNode Folder(string uid, string? parent, string name) => new(uid, parent, name, IsFolder: true, IsTrashed: false, null);

    private static Exception Failure(string name) => name switch
    {
        "node-not-found" => new NodeNotFoundException("gone"),
        "same-name" => new NodeWithSameNameExistsException("taken"),
        "api-does-not-exist" => new ProtonApiException("gone", 422, 2501),
        "api-already-exists" => new ProtonApiException("taken", 422, 2500),
        "api-quota" => new ProtonApiException("full", 422, 200_001),
        "api-too-many-children" => new ProtonApiException("crowded", 422, 200_300),
        "api-server" => new ProtonApiException("busy", 503, 0),
        "too-many-requests" => new TooManyRequestsException("slow down"),
        "connection" => new HttpRequestException(HttpRequestError.ConnectionError, "refused"),
        "socket" => new HttpRequestException("reset", new SocketException((int)SocketError.ConnectionReset)),
        "timeout" => new TimeoutException("late"),
        "http-timeout" => new TaskCanceledException("late", new TimeoutException("late")),
        "integrity" => new DataIntegrityException("manifest"),
        _ => new InvalidOperationException("something else"),
    };

    private static async Task<FileSystemClientException<string>> Fails(Func<Task> action) =>
        await Assert.ThrowsAsync<FileSystemClientException<string>>(action);

    private static async Task<List<NodeInfo<string>>> ToListAsync(IAsyncEnumerable<NodeInfo<string>> items)
    {
        var list = new List<NodeInfo<string>>();
        await foreach (var item in items)
        {
            list.Add(item);
        }

        return list;
    }

    /// <summary>The failure the runtime raises when a connection's certificate is refused, the refusal carried inside it.</summary>
    private static HttpRequestException CertificateRefused() =>
        new(HttpRequestError.SecureConnectionError, "The SSL connection could not be established, see inner exception.",
            new System.Security.Authentication.AuthenticationException("The remote certificate was rejected by the provided RemoteCertificateValidationCallback."));

    /// <summary>
    /// A Drive in plain records: lookups and listings return trashed nodes as well, so the adapter's own skipping is what
    /// is tested; creations and moves are refused on a taken name, and a move whose current parent or name no longer
    /// holds is refused, as Proton refuses them. Every change is recorded, an injected failure is thrown by every node read, a lookup, a batched read or a
    /// listing, and the change feed throws its own.
    /// </summary>
    private sealed class FakeDrive(params DriveNode[] nodes) : IDriveNodes
    {
        private readonly List<DriveNode> _nodes = [.. nodes];

        public Exception? Failure { get; init; }

        public int Reads { get; private set; }

        /// <summary>Gets the volume's change feed, oldest first.</summary>
        public List<DriveChange> Feed { get; } = [];

        /// <summary>Gets or sets whether the feed, once it has given its changes, waits for more until its reading is cancelled.</summary>
        public bool FeedStalls { get; set; }

        /// <summary>Gets or sets a failure the feed throws when it is read, standing in for a feed that cannot be reached.</summary>
        public Exception? FeedFailure { get; set; }

        /// <summary>Gets or sets the identity of a node whose reads fail, standing in for a read that cannot complete.</summary>
        public string? Unreadable { get; set; }

        public List<string> Changes { get; } = [];

        /// <summary>Gets or sets what a folder's creation answers in place of the folder made, standing in for a create Proton answers wrongly.</summary>
        public Func<DriveNode, DriveNode>? CreatedAnswer { get; set; }

        /// <summary>Gets or sets what a listing of a folder answers in place of its children, standing in for a listing Proton answers wrongly.</summary>
        public Func<string, IEnumerable<DriveNode>>? Listing { get; set; }

        public void Add(DriveNode node) => _nodes.Add(node);

        public void Remove(string uid) => _nodes.RemoveAll(node => node.Uid == uid);

        public Task<DriveNode?> GetAsync(string uid, CancellationToken cancellationToken)
        {
            Reads++;
            if (uid == Unreadable)
            {
                return Task.FromException<DriveNode?>(new HttpRequestException("unreachable", null, HttpStatusCode.BadGateway));
            }

            if (AloneAnswer is { } alone)
            {
                try
                {
                    return Task.FromResult(alone(uid));
                }
                catch (Exception exception)
                {
                    return Task.FromException<DriveNode?>(exception);
                }
            }

            return Failure is { } failure ? Task.FromException<DriveNode?>(failure) : Task.FromResult(_nodes.FirstOrDefault(node => node.Uid == uid));
        }

        public int BatchReads { get; private set; }

        public async IAsyncEnumerable<DriveNode> GetManyAsync(IReadOnlyCollection<string> uids, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Reads++;
            BatchReads++;
            await Task.Yield();
            if (Failure is { } failure)
            {
                throw failure;
            }

            // A batch holding a node that cannot be read fails whole, as Proton's batched read does.
            if (Unreadable is { } unreadable && uids.Contains(unreadable))
            {
                throw new HttpRequestException("unreachable", null, HttpStatusCode.BadGateway);
            }

            foreach (var extra in ExtrasLead ? ExtraBatchAnswer?.Invoke(uids) ?? [] : [])
            {
                yield return extra;
            }

            foreach (var node in _nodes.Where(node => uids.Contains(node.Uid) && !BatchOmits.Contains(node.Uid)).ToArray())
            {
                yield return node;
            }

            foreach (var extra in ExtrasLead ? [] : ExtraBatchAnswer?.Invoke(uids) ?? [])
            {
                yield return extra;
            }
        }

        /// <summary>What a lookup of one node answers in place of the tree, or throws; null reads every node as the tree holds it.</summary>
        public Func<string, DriveNode?>? AloneAnswer { get; set; }

        /// <summary>Identities a batched read leaves out of its answer although a lookup of each alone finds it.</summary>
        public HashSet<string> BatchOmits { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Gets or sets whether the nodes a hostile batched read adds come before the true answer rather than after it.</summary>
        public bool ExtrasLead { get; set; }

        /// <summary>Nodes a hostile batched read adds to its answer, whether or not they were asked for.</summary>
        public Func<IReadOnlyCollection<string>, IEnumerable<DriveNode>>? ExtraBatchAnswer { get; set; }

        /// <summary>Identities a stale Trash enumeration still names after their objects left Trash.</summary>
        public IReadOnlyCollection<string> StaleTrash { get; set; } = [];

        public async IAsyncEnumerable<DriveNode> ChildrenAsync(string folderUid, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Reads++;
            await Task.Yield();
            if (Failure is { } failure)
            {
                throw failure;
            }

            foreach (var node in Listing?.Invoke(folderUid) ?? _nodes.Where(node => node.ParentUid == folderUid).ToArray())
            {
                yield return node;
            }
        }

        public Task<DriveNode> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken)
        {
            EnsureFree(parentUid, name);
            var folder = Folder($"vol~new-{_nodes.Count}", parentUid, name);
            _nodes.Add(folder);
            Changes.Add($"create {parentUid} {name}");
            return Task.FromResult(CreatedAnswer?.Invoke(folder) ?? folder);
        }

        public Task MoveAsync(string uid, string currentParentUid, string currentName, string targetParentUid, string targetName, CancellationToken cancellationToken)
        {
            var node = Single(uid);
            if (node.ParentUid != currentParentUid || node.Name != currentName)
            {
                throw new ProtonApiException("stale", 422, 2001);
            }

            EnsureFree(targetParentUid, targetName);
            _nodes[_nodes.IndexOf(node)] = node with { ParentUid = targetParentUid, Name = targetName };
            Changes.Add($"move {uid} from {currentParentUid}/{currentName} to {targetParentUid}/{targetName}");
            return Task.CompletedTask;
        }

        public Task TrashAsync(string uid, CancellationToken cancellationToken)
        {
            var node = Single(uid);
            _nodes[_nodes.IndexOf(node)] = node with { IsTrashed = true };
            Changes.Add($"trash {uid}");
            return Task.CompletedTask;
        }

        public Task RestoreAsync(string uid, CancellationToken cancellationToken)
        {
            var node = Single(uid);
            _nodes[_nodes.IndexOf(node)] = node with { IsTrashed = false };
            Changes.Add($"restore {uid}");
            return Task.CompletedTask;
        }

        public List<string> Purged { get; } = [];

        /// <summary>The trashed objects themselves, as Proton lists them; a node beneath a trashed folder is not marked, so it is not listed.</summary>
        public async IAsyncEnumerable<string> TrashedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Reads++;
            await Task.Yield();
            foreach (var node in _nodes.Where(node => node.IsTrashed).ToArray())
            {
                yield return node.Uid;
            }

            foreach (var uid in StaleTrash)
            {
                yield return uid;
            }
        }

        public Task DeleteForGoodAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken)
        {
            foreach (var uid in uids)
            {
                var node = Single(uid);
                if (!node.IsTrashed)
                {
                    throw new InvalidOperationException("Only an object in Trash is deleted for good");
                }

                _nodes.Remove(node);
                Purged.Add(uid);
            }

            return Task.CompletedTask;
        }

        public List<(string? Parent, string? Name, string? MediaType, string? AttemptId, DateTime? Time, string? OnRevision, string NodeUid, string? RevisionUid)> Uploads { get; } = [];

        public Dictionary<string, byte[]> Content { get; } = new(StringComparer.Ordinal);

        public bool FailDownloads { get; set; }

        /// <summary>Gets or sets whether an upload's answer is lost after Proton has committed it, as a dropped connection loses it.</summary>
        public bool LoseUploadAnswers { get; set; }

        /// <summary>Gets or sets what happens once an upload has begun reaching the drive, before its content is received.</summary>
        public Action? WhileReceiving { get; set; }

        /// <summary>Gets or sets whether an upload is compared with its expected digest before it commits, as Proton's uploader compares it.</summary>
        public bool VerifiesDigests { get; set; } = true;

        public Task<IDriveUpload> BeginFileAsync(string parentUid, string name, string mediaType, long size, DateTime? lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
            Task.FromResult<IDriveUpload>(new FakeUpload(this, bytes =>
            {
                EnsureFree(parentUid, name);
                var uid = $"vol~file-{_nodes.Count}";
                var revision = $"{uid}~r1";
                _nodes.Add(new DriveNode(uid, parentUid, name, IsFolder: false, IsTrashed: false, new DriveRevision(revision, bytes.Length, bytes.Length + 512, Sha1.Of(bytes), attemptId, DateTime.UtcNow, lastWriteTimeUtc, Sha1Verified: true)));
                Uploads.Add((parentUid, name, mediaType, attemptId, lastWriteTimeUtc, null, uid, revision));
                return (uid, revision);
            }));

        public Task<IDriveUpload> BeginRevisionAsync(string activeRevisionUid, long size, DateTime lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
            Task.FromResult<IDriveUpload>(new FakeUpload(this, bytes =>
            {
                var node = _nodes.Single(candidate => candidate.Revision?.Uid == activeRevisionUid);
                var revision = $"{node.Uid}~r{_nodes.Count + 100}";
                _nodes[_nodes.IndexOf(node)] = node with { Revision = new DriveRevision(revision, bytes.Length, bytes.Length + 512, Sha1.Of(bytes), attemptId, DateTime.UtcNow, lastWriteTimeUtc, Sha1Verified: true) };
                Uploads.Add((null, null, null, attemptId, lastWriteTimeUtc, activeRevisionUid, node.Uid, revision));
                return (node.Uid, revision);
            }));

        public Task<IDriveDownload> OpenAsync(string revisionUid, CancellationToken cancellationToken) =>
            Task.FromResult<IDriveDownload>(new FakeDownload(this, revisionUid));

        /// <summary>Without a cursor, the latest change; with one, every change after it, or the whole feed after one it never issued.</summary>
        public async IAsyncEnumerable<DriveChange> ChangesAsync(string rootUid, string? cursor, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (FeedFailure is { } feedFailure)
            {
                throw feedFailure;
            }

            if (cursor is null)
            {
                yield return new DriveChange(Feed.Count == 0 ? "e0" : Feed[^1].Id, DriveChangeKind.CursorAdvanced);
                yield break;
            }

            foreach (var change in Feed.Skip(Feed.FindIndex(change => change.Id == cursor) + 1).ToArray())
            {
                yield return change;
            }

            if (FeedStalls)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        private DriveNode Single(string uid) => Failure is { } failure ? throw failure : _nodes.Single(node => node.Uid == uid);

        private void EnsureFree(string parentUid, string name)
        {
            if (Failure is { } failure)
            {
                throw failure;
            }

            if (_nodes.Any(node => node.ParentUid == parentUid && node.Name == name && !node.IsTrashed))
            {
                throw new NodeWithSameNameExistsException("taken");
            }
        }
    }

    /// <summary>
    /// Reads the whole content, checks it against the expected digest as the SDK does, commits it, and then reads the
    /// content's length, as the SDK does for its upload telemetry once an upload has succeeded.
    /// </summary>
    private sealed class FakeUpload(FakeDrive drive, Func<byte[], (string, string)> commit) : IDriveUpload
    {
        public async Task<(string NodeUid, string RevisionUid)> SendAsync(Stream content, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken)
        {
            var bytes = new MemoryStream();
            drive.WhileReceiving?.Invoke();
            await content.CopyToAsync(bytes, cancellationToken);
            if (drive.VerifiesDigests && expectedSha1 is { } expected && !Sha1.Of(bytes.ToArray()).AsSpan().SequenceEqual(expected.Span))
            {
                throw new ChecksumMismatchIntegrityException("digest differs");
            }

            var (node, revision) = commit(bytes.ToArray());
            drive.Content[revision] = bytes.ToArray();
            _ = content.Length;
            if (drive.LoseUploadAnswers)
            {
                throw new HttpRequestException("connection lost after the commit", null, HttpStatusCode.BadGateway);
            }

            return (node, revision);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Copies a stored revision, or fails verification after copying when the drive is set to.</summary>
    private sealed class FakeDownload(FakeDrive drive, string revisionUid) : IDriveDownload
    {
        public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(drive.Content[revisionUid], cancellationToken);
            if (drive.FailDownloads)
            {
                throw new DataIntegrityException("manifest");
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
