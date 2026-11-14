using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>What the client takes from a batched answer or from the folders above a node, each checked against what was asked and what the answer proves.</summary>
public sealed partial class RemoteAdapterTests
{
    private static DriveInspector Inspector(IDriveNodes drive) => new(drive, Root, new AttemptScope());

    /// <summary>A live node the feed's batched read leaves out is read alone, so the update it carried reaches the engine as an update, never as a deletion.</summary>
    [Fact]
    public async Task AnUpdateABatchLeavesOutReachesTheEngineAsAnUpdate()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~a"));
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entry = Assert.Single(Assert.Single(batches).Entries);
        Assert.NotEqual(EventLogChangeType.Deleted, entry.ChangeType);
        Assert.Equal("vol~a", entry.Id);
    }

    /// <summary>A difference handed over whose node a batch leaves out is read alone, so it reaches the engine as the change it is, never as a deletion.</summary>
    [Fact]
    public async Task AHandedOverNodeABatchLeavesOutReachesTheEngineAsItStands()
    {
        var drive = Tree();
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        log.HandOver([new VerifierCandidate("vol~a", Root, VerifierCandidateKind.Differs)]);
        await log.GetEventsAsync();

        var entry = Assert.Single(Assert.Single(batches).Entries);
        Assert.NotEqual(EventLogChangeType.Deleted, entry.ChangeType);
        Assert.Equal("vol~a", entry.Id);
    }

    /// <summary>The state of a node a batch leaves out is read alone, so a node Proton holds never reads as one it does not.</summary>
    [Fact]
    public async Task TheStateOfANodeABatchLeavesOutIsReadAlone()
    {
        var drive = Tree();
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };

        var states = await Inspector(drive).StatesAsync(["vol~a", "vol~docs"], Cancel);

        Assert.Equal("a.txt", states["vol~a"].Name);
        Assert.True(states.ContainsKey("vol~docs"));
    }

    /// <summary>A live node a batch leaves out reads alone as live, so it is never reported gone.</summary>
    [Fact]
    public async Task ANodeABatchLeavesOutIsReadAloneBeforeItCanBeCalledAbsent()
    {
        var drive = Tree();
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };

        var looked = await Inspector(drive).LookupManyAsync(["vol~a", "vol~docs"], Cancel);

        Assert.Equal(RemoteLookupKind.Live, looked["vol~a"].Kind);
        Assert.Equal("a.txt", looked["vol~a"].Node!.Name);
        Assert.Equal(RemoteLookupKind.Live, looked["vol~docs"].Kind);
    }

    /// <summary>A node that also reads alone as gone is absent, the root having been read.</summary>
    [Fact]
    public async Task ANodeGoneBothInTheBatchAndAloneIsAbsent()
    {
        var looked = await Inspector(Tree()).LookupManyAsync(["vol~gone", "vol~a"], Cancel);

        Assert.Equal(RemoteLookupKind.Absent, looked["vol~gone"].Kind);
        Assert.Equal(RemoteLookupKind.Live, looked["vol~a"].Kind);
    }

    /// <summary>A failed read of an omitted node proves nothing, and the whole answer reads as unreadable, as any failed read does.</summary>
    [Fact]
    public async Task AnOmittedNodeThatCannotBeReadAloneIsUnreadable()
    {
        var drive = Tree();
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };
        drive.AloneAnswer = _ => throw new HttpRequestException("unreachable");

        var looked = await Inspector(drive).LookupManyAsync(["vol~a"], Cancel);

        Assert.Equal(RemoteLookupKind.Unreadable, looked["vol~a"].Kind);
    }

    /// <summary>A node read alone that comes back under another identity is no answer about the one asked for.</summary>
    [Fact]
    public async Task AnOmittedNodeAnsweredAsAnotherIsUnreadable()
    {
        var drive = Tree();
        drive.BatchOmits = new HashSet<string>(StringComparer.Ordinal) { "vol~a" };
        drive.AloneAnswer = uid => uid == "vol~a" ? Folder("vol~docs", Root, "docs") : Folder(Root, null, "Synced");

        var looked = await Inspector(drive).LookupManyAsync(["vol~a"], Cancel);

        Assert.Equal(RemoteLookupKind.Unreadable, looked["vol~a"].Kind);
    }

    /// <summary>A file can hold nothing, so a chain of parents running through one places nothing and the node reads unreadable.</summary>
    [Fact]
    public async Task ALookupBeneathAnAncestorThatIsNoFolderIsUnreadable()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~folder", Root, "a-file", "vol~folder~r1", 1),
            File("vol~child", "vol~folder", "victim.txt", "vol~child~r1", 1));

        Assert.Equal(RemoteLookupKind.Unreadable, (await Inspector(drive).GetNodeAsync("vol~child", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Unreadable, (await Inspector(drive).LookupManyAsync(["vol~child"], Cancel))["vol~child"].Kind);
        Assert.Null(await Inspector(drive).AncestryAsync("vol~child", Cancel));
    }

    /// <summary>An ancestor answered under another identity is no answer about the folder asked for, so nothing is placed by it.</summary>
    [Fact]
    public async Task ALookupWhoseAncestorIsAnsweredAsAnotherIsUnreadable()
    {
        var root = Folder(Root, null, "Synced");
        DriveNode[] nodes = [root, Folder("vol~docs", Root, "docs"), Folder("vol~deep", "vol~docs", "deep"), File("vol~d", "vol~deep", "d.txt", "vol~d~r1", 2)];
        var drive = new FakeDrive(nodes) { AloneAnswer = uid => uid == "vol~deep" ? root : nodes.FirstOrDefault(node => node.Uid == uid) };
        var inspector = Inspector(drive);

        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.GetNodeAsync("vol~d", Cancel)).Kind);
        Assert.Equal(RemoteLookupKind.Unreadable, (await inspector.LookupManyAsync(["vol~d"], Cancel))["vol~d"].Kind);
        Assert.Null(await inspector.AncestryAsync("vol~d", Cancel));
    }

    /// <summary>A node asked for by its identity and answered under another is no answer about it.</summary>
    [Fact]
    public async Task ALookupAnsweredAsAnotherIsUnreadable()
    {
        var drive = Tree();
        drive.AloneAnswer = uid => uid == "vol~a" ? Folder("vol~docs", Root, "docs") : Folder(Root, null, "Synced");

        Assert.Equal(RemoteLookupKind.Unreadable, (await Inspector(drive).GetNodeAsync("vol~a", Cancel)).Kind);
    }

    private static async Task<EventLogEntry<string>> ChangeBeneathAsync(DriveNode parent)
    {
        var drive = new FakeDrive(Folder(Root, null, "Synced"), parent, File("vol~child", parent.Uid, "victim.txt", "vol~child~r1", 1));
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~child", parent.Uid));

        await log.GetEventsAsync();

        return batches.SelectMany(batch => batch.Entries).Single();
    }

    /// <summary>An ancestor whose name did not verify supplies no path, so the root is read whole and no exclusion is decided from it.</summary>
    [Fact]
    public async Task AnAncestorWhoseSignatureFailedGivesAChangeNoPath()
    {
        var change = await ChangeBeneathAsync(Folder("vol~folder", Root, "forged") with { Authorship = Authorship.Failed });

        Assert.Equal(EventLogChangeType.Skipped, change.ChangeType);
        Assert.Null(change.Path);
    }

    /// <summary>A grandparent whose name did not verify counts as a parent's does.</summary>
    [Fact]
    public async Task AGrandparentWhoseSignatureFailedGivesAChangeNoPath()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            Folder("vol~upper", Root, "forged") with { Authorship = Authorship.Failed },
            Folder("vol~folder", "vol~upper", "folder"),
            File("vol~child", "vol~folder", "victim.txt", "vol~child~r1", 1));
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~child", "vol~folder"));

        await log.GetEventsAsync();

        var change = batches.SelectMany(batch => batch.Entries).Single();
        Assert.Equal(EventLogChangeType.Skipped, change.ChangeType);
        Assert.Null(change.Path);
    }

    /// <summary>A file can hold nothing, so one standing as a parent proves nothing about where the child lies.</summary>
    [Fact]
    public async Task AParentThatIsNoFolderLeavesAChangeUnproved()
    {
        var change = await ChangeBeneathAsync(File("vol~folder", Root, "a-file", "vol~folder~r1", 1));

        Assert.Equal(EventLogChangeType.Deleted, change.ChangeType);
        Assert.Null(change.Path);
    }

    /// <summary>A node trashed beneath an untrusted ancestor is reported by identity alone, which the deletion guard confirms against the node.</summary>
    [Fact]
    public async Task ADeletionBeneathAnAncestorWhoseSignatureFailedCarriesNoPath()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            Folder("vol~folder", Root, "forged") with { Authorship = Authorship.Failed },
            File("vol~child", "vol~folder", "victim.txt", "vol~child~r1", 1) with { IsTrashed = true });
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~child", "vol~folder", IsTrashed: true));

        await log.GetEventsAsync();

        var change = batches.SelectMany(batch => batch.Entries).Single();
        Assert.Equal(EventLogChangeType.Deleted, change.ChangeType);
        Assert.Null(change.Path);
    }

    /// <summary>An ancestor answered without being asked for is not taken for the folder it names, so a read of it alone places the object.</summary>
    [Fact]
    public async Task TrashTakesOnlyTheFoldersEachLevelAskedFor()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            Folder("vol~outside", null, "outside"),
            Folder("vol~b", "vol~outside", "b"),
            Folder("vol~a", "vol~b", "a"),
            File("vol~trash", "vol~a", "victim.txt", "vol~trash~r1", 1) with { IsTrashed = true });
        drive.ExtraBatchAnswer = asked => asked.Contains("vol~a") ? [Folder("vol~b", Root, "b")] : [];

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Empty(listed);
    }

    /// <summary>One answer naming a folder twice in two ways says nothing about it, so it is read alone.</summary>
    [Fact]
    public async Task TrashReadsAloneAFolderItsBatchAnsweredTwiceInContradiction()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            Folder("vol~outside", null, "outside"),
            Folder("vol~a", "vol~outside", "a"),
            File("vol~trash", "vol~a", "victim.txt", "vol~trash~r1", 1) with { IsTrashed = true });
        drive.ExtrasLead = true;
        drive.ExtraBatchAnswer = asked => asked.Contains("vol~a") ? [Folder("vol~a", Root, "a")] : [];

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Empty(listed);
    }

    /// <summary>A file standing above a trashed object places nothing beneath the root.</summary>
    [Fact]
    public async Task TrashPlacesNothingBeneathAnAncestorThatIsNoFolder()
    {
        var drive = new FakeDrive(
            Folder(Root, null, "Synced"),
            File("vol~a", Root, "a", "vol~a~r1", 1),
            File("vol~trash", "vol~a", "victim.txt", "vol~trash~r1", 1) with { IsTrashed = true });

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Empty(listed);
    }

    /// <summary>Each trashing of an object reads as its own, which is what a purge plan binds.</summary>
    [Fact]
    public async Task TrashReportsWhenEachObjectWasMovedToTrash()
    {
        var when = new DateTime(2026, 11, 8, 12, 0, 0, DateTimeKind.Utc);
        var drive = new FakeDrive(Folder(Root, null, "Synced"), File("vol~trash", Root, "victim.txt", "vol~trash~r1", 1) with { IsTrashed = true, TrashTime = when });

        var listed = await new RemoteTrash(drive, Root).ListAsync(Cancel);

        Assert.Equal(when.ToString("O", System.Globalization.CultureInfo.InvariantCulture), Assert.Single(listed).TrashedAt);
    }
}
