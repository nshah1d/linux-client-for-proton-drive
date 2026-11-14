using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The remote event source over the volume's change feed: where it starts, how a change becomes an entry beneath the
/// root, when its cursor is recorded, and where it stops.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    /// <summary>
    /// A reading of the feed that stalls stops when the pass it serves is cancelled, reports the stop as work
    /// outstanding, and leaves the cursor where the engine last processed it.
    /// </summary>
    [Fact]
    public async Task StalledFeedStopsWhenItsPassIsCancelled()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.CursorAdvanced));
        var (log, store, _) = EventLog(drive, cursor: "e0");
        drive.FeedStalls = true;
        using var pass = new CancellationTokenSource();
        log.UseCancellation(pass.Token);

        var reading = log.GetEventsAsync();
        pass.CancelAfter(TimeSpan.FromMilliseconds(200));
        await reading.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains("interrupted", log.Problem, StringComparison.Ordinal);
        Assert.Equal("e0", store.Get<string>(RemoteEventLog.CursorKey));
    }

    /// <summary>
    /// A feed that cannot be reached because Proton's certificate is refused reports the refusal itself,
    /// not only that the connection could not be made, and counts as a failed link, so the run ends and the root says why.
    /// </summary>
    [Fact]
    public async Task AFeedBehindARefusedCertificateNamesTheRefusalAndEndsTheRun()
    {
        var drive = Tree();
        drive.FeedFailure = CertificateRefused();
        var watched = new LinkWatch(drive);
        var (log, _, _) = EventLog(watched, cursor: "e0");

        await log.GetEventsAsync();

        Assert.Contains("certificate was rejected", log.Problem, StringComparison.Ordinal);
        Assert.Equal(1, watched.Failures);
        Assert.Contains("certificate was rejected", watched.LastFailure, StringComparison.Ordinal);
        Assert.Equal(FileSystemErrorCode.NetworkError, RemoteErrors.Map(CertificateRefused(), "node").ErrorCode);
        Assert.Contains("certificate was rejected", RemoteErrors.Map(CertificateRefused(), "node").Message, StringComparison.Ordinal);
    }

    /// <summary>With no cursor recorded, the latest change becomes the cursor, delivered with a request to read the root whole.</summary>
    [Fact]
    public async Task FirstReadTakesTheLatestChangeAndAsksForTheRootWhole()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.CursorAdvanced));
        var (log, store, batches) = EventLog(drive);

        await log.GetEventsAsync();

        var batch = Assert.Single(batches);
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(batch.Entries).ChangeType);
        Assert.Equal((3, string.Empty), (batch.VolumeId, batch.Scope));
        Assert.Null(store.Get<string>(RemoteEventLog.CursorKey));
        batch.ConsiderEventsProcessed();
        Assert.Equal("e1", store.Get<string>(RemoteEventLog.CursorKey));
        Assert.Null(log.Problem);
    }

    /// <summary>
    /// A whole read asked for, as while a root cannot be reached, is made at the next reading even
    /// across a restart, takes the latest change as the cursor, and stays asked for until the engine processes it.
    /// </summary>
    [Fact]
    public async Task WholeReadAskedForSurvivesARestartUntilTheEngineProcessesIt()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e5", DriveChangeKind.CursorAdvanced));
        var (log, store, _) = EventLog(drive, cursor: "e0");
        log.RequestWholeRead(WholeReadCause.Reconcile);

        var restarted = new RemoteEventLog(drive, Root, volumeId: 3);
        var batches = new List<EventLogEntriesReceivedEventArgs<string>>();
        restarted.LogEntriesReceived += (_, batch) => batches.Add(batch);
        restarted.UseCursorStore(store, store);
        restarted.Enable();
        await restarted.GetEventsAsync();

        var whole = Assert.Single(batches);
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(whole.Entries).ChangeType);
        Assert.Equal([WholeReadCause.Reconcile], restarted.WholeReads.UnderWay?.Causes);
        Assert.False(string.IsNullOrEmpty(store.Get<string>(RemoteEventLog.WholeReadKey)));
        whole.ConsiderEventsProcessed();
        Assert.Equal(("e5", string.Empty), (store.Get<string>(RemoteEventLog.CursorKey), store.Get<string>(RemoteEventLog.WholeReadKey)));
    }

    /// <summary>
    /// The nodes of a window of changes are read in one batched request, not one request each, so a
    /// root reading a busy volume's feed does not pay a round trip for every change outside it.
    /// </summary>
    [Fact]
    public async Task ChangedNodesAreReadInOneBatch()
    {
        var drive = Tree();
        foreach (var (id, node) in new[] { ("e1", "vol~a"), ("e2", "vol~d"), ("e3", "vol~deep"), ("e4", "vol~stray") })
        {
            drive.Feed.Add(new DriveChange(id, DriveChangeKind.NodeUpdated, node, null));
        }

        var (log, _, batches) = EventLog(drive, cursor: "e0");
        await log.GetEventsAsync();

        Assert.Equal(1, drive.BatchReads);
        Assert.Equal(4, Assert.Single(batches).Entries.Count);
        Assert.Null(log.Problem);
    }

    /// <summary>
    /// Event identifiers are opaque, so the cursor recorded is the last one the feed delivered, in the
    /// feed's own order, never the largest by its text.
    /// </summary>
    [Fact]
    public async Task CursorFollowsTheFeedsOrderNeverTheIdentifiersText()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("zz9", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        drive.Feed.Add(new DriveChange("aa1", DriveChangeKind.CursorAdvanced));
        drive.Feed.Add(new DriveChange("m5", DriveChangeKind.NodeUpdated, "vol~deep", "vol~docs"));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();
        foreach (var batch in batches)
        {
            batch.ConsiderEventsProcessed();
        }

        Assert.Equal("m5", store.Get<string>(RemoteEventLog.CursorKey));
        Assert.Null(log.Problem);
    }

    /// <summary>A change beneath the root is delivered with its path from the root, its parent, name, revision, claimed size and kind.</summary>
    [Fact]
    public async Task ChangesBeneathTheRootCarryTheirPaths()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.NodeUpdated, "vol~deep", "vol~docs"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entries = Assert.Single(batches).Entries.ToList();
        Assert.Equal(
            (EventLogChangeType.ChangedOrMoved, "docs/deep/d.txt", "vol~deep", "d.txt", "vol~d~r1", (long?)2, FileAttributes.Normal),
            (entries[0].ChangeType, entries[0].Path, entries[0].ParentId, entries[0].Name, entries[0].RevisionId, entries[0].Size, entries[0].Attributes));
        Assert.Equal(
            (EventLogChangeType.ChangedOrMoved, "docs/deep", FileAttributes.Directory, (string?)null, (long?)null),
            (entries[1].ChangeType, entries[1].Path, entries[1].Attributes, entries[1].RevisionId, entries[1].Size));
        Assert.Null(log.Problem);
    }

    /// <summary>A change to a file whose uploader claimed no size carries the size Proton stores, which the engine holds in its place.</summary>
    [Fact]
    public async Task AChangeToAFileWhoseUploaderClaimedNoSizeCarriesItsStoredSize()
    {
        var drive = Tree();
        drive.Remove("vol~d");
        drive.Add(File("vol~d", "vol~deep", "d.txt", "vol~d~r1", 0) with { Revision = new DriveRevision("vol~d~r1", null, 514, null, null) });
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entry = Assert.Single(Assert.Single(batches).Entries);
        Assert.Equal(("docs/deep/d.txt", (long?)null, (long?)514), (entry.Path, entry.Size, entry.SizeOnStorage));
        Assert.Null(log.Problem);
    }

    /// <summary>A folder moved to Trash, and a node beneath it, are deletions carrying their paths, so the deletion guard can check them.</summary>
    [Fact]
    public async Task TrashBeneathTheRootIsADeletionWithItsPath()
    {
        var drive = Tree();
        await drive.TrashAsync("vol~docs", Cancel);
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~docs", Root, IsTrashed: true));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entries = Assert.Single(batches).Entries.ToList();
        Assert.Equal((EventLogChangeType.Deleted, "docs", FileAttributes.Directory), (entries[0].ChangeType, entries[0].Path, entries[0].Attributes));
        Assert.Equal((EventLogChangeType.Deleted, "docs/deep/d.txt", "vol~d"), (entries[1].ChangeType, entries[1].Path, entries[1].Id));
    }

    /// <summary>
    /// A node whose parents lead to a top folder other than the root is reported gone from view by identity and kind; a
    /// node whose parents cannot be followed, because one of them Proton reports does not exist, is not proved to have
    /// left and is reported as a deletion by identity alone, which the deletion guard confirms against the node; a node
    /// deleted for good or no longer found is reported by identity alone; and none of them carries a path.
    /// </summary>
    [Fact]
    public async Task NodesOutsideTheRootAndNodesGoneCarryOnlyTheirIdentity()
    {
        var drive = Tree();
        drive.Add(Folder("vol~top", null, "Other"));
        drive.Add(File("vol~away", "vol~top", "away.txt", "vol~away~r1", 1));
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~away", "vol~top"));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.NodeUpdated, "vol~stray", "vol~outside"));
        drive.Feed.Add(new DriveChange("e3", DriveChangeKind.NodeDeleted, "vol~purged", "vol~docs"));
        drive.Feed.Add(new DriveChange("e4", DriveChangeKind.NodeUpdated, "vol~vanished", Root));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entries = Assert.Single(batches).Entries.ToList();
        Assert.Equal((EventLogChangeType.DeletedOrMovedFrom, "vol~away", FileAttributes.Normal, (string?)null), (entries[0].ChangeType, entries[0].Id, entries[0].Attributes, entries[0].Path));
        Assert.Equal((EventLogChangeType.Deleted, "vol~stray", "vol~outside", (string?)null), (entries[1].ChangeType, entries[1].Id, entries[1].ParentId, entries[1].Path));
        Assert.Equal((EventLogChangeType.Deleted, "vol~purged", "vol~docs", (string?)null), (entries[2].ChangeType, entries[2].Id, entries[2].ParentId, entries[2].Path));
        Assert.Equal((EventLogChangeType.Deleted, "vol~vanished", (string?)null), (entries[3].ChangeType, entries[3].Id, entries[3].Path));
    }

    /// <summary>
    /// The cursor is recorded only when the engine processes a batch; a batch delivered and not yet processed is not read
    /// twice by the same source, and is read again after a restart.
    /// </summary>
    [Fact]
    public async Task CursorIsRecordedOnlyWhenTheEngineProcessesTheBatch()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~a", Root));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.CursorAdvanced));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();
        await log.GetEventsAsync();
        Assert.Equal("a.txt", Assert.Single(Assert.Single(batches).Entries).Path);
        Assert.Equal("e0", store.Get<string>(RemoteEventLog.CursorKey));

        var restarted = new RemoteEventLog(drive, Root, volumeId: 3);
        var replayed = new List<EventLogEntriesReceivedEventArgs<string>>();
        restarted.LogEntriesReceived += (_, batch) => replayed.Add(batch);
        restarted.UseCursorStore(store, store);
        restarted.Enable();
        await restarted.GetEventsAsync();
        Assert.Equal("a.txt", Assert.Single(Assert.Single(replayed).Entries).Path);

        batches[0].ConsiderEventsProcessed();
        Assert.Equal("e2", store.Get<string>(RemoteEventLog.CursorKey));
    }

    /// <summary>A cursor that moves with no change to apply is delivered in an empty batch, so it is recorded once processed.</summary>
    [Fact]
    public async Task CursorAdvanceAloneIsRecorded()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.CursorAdvanced));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        Assert.Empty(Assert.Single(batches).Entries);
        batches[0].ConsiderEventsProcessed();
        Assert.Equal("e1", store.Get<string>(RemoteEventLog.CursorKey));
    }

    /// <summary>A loss of continuity delivers what came before it, then asks for the root to be read whole from the new cursor.</summary>
    [Fact]
    public async Task ContinuityLossAsksForTheRootWhole()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~a", Root));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.ContinuityLost));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        Assert.Equal(2, batches.Count);
        Assert.Equal(EventLogChangeType.ChangedOrMoved, Assert.Single(batches[0].Entries).ChangeType);
        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(batches[1].Entries).ChangeType);
        batches[0].ConsiderEventsProcessed();
        Assert.Equal("e1", store.Get<string>(RemoteEventLog.CursorKey));
        batches[1].ConsiderEventsProcessed();
        Assert.Equal("e2", store.Get<string>(RemoteEventLog.CursorKey));
    }

    /// <summary>A change that cannot be read stops the reading there, after what came before it, is reported, and is read again next time.</summary>
    [Fact]
    public async Task ReadThatFailsStopsAtThatChange()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~a", Root));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        drive.Feed.Add(new DriveChange("e3", DriveChangeKind.NodeUpdated, "vol~deep", "vol~docs"));
        drive.Unreadable = "vol~d";
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();
        Assert.Equal("a.txt", Assert.Single(Assert.Single(batches).Entries).Path);
        Assert.Contains("e1", log.Problem, StringComparison.Ordinal);
        batches[0].ConsiderEventsProcessed();
        Assert.Equal("e1", store.Get<string>(RemoteEventLog.CursorKey));

        drive.Unreadable = null;
        await log.GetEventsAsync();
        Assert.Equal(["docs/deep/d.txt", "docs/deep"], batches[1].Entries.Select(entry => entry.Path));
        Assert.Null(log.Problem);
    }

    /// <summary>Losing access to the volume's changes, or the root going to Trash, stops the reading with the reason and applies nothing past it.</summary>
    [Fact]
    public async Task LostAccessAndARootInTrashStopTheReading()
    {
        var drive = Tree();
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~a", Root));
        drive.Feed.Add(new DriveChange("e2", DriveChangeKind.ScopeAccessLost));
        drive.Feed.Add(new DriveChange("e3", DriveChangeKind.NodeUpdated, "vol~d", "vol~deep"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();
        Assert.Equal("a.txt", Assert.Single(Assert.Single(batches).Entries).Path);
        Assert.StartsWith("Access to Proton Drive's changes was lost", log.Problem, StringComparison.Ordinal);

        var trashed = Tree();
        await trashed.TrashAsync(Root, Cancel);
        trashed.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, Root, null, IsTrashed: true));
        trashed.Feed.Add(new DriveChange("e2", DriveChangeKind.NodeUpdated, "vol~a", Root));
        var (stopped, _, none) = EventLog(trashed, cursor: "e0");

        await stopped.GetEventsAsync();
        Assert.Empty(none);
        Assert.StartsWith("The Proton Drive folder is in Trash", stopped.Problem, StringComparison.Ordinal);
    }

    /// <summary>A live node whose name cannot be decrypted asks for the root to be read whole rather than being delivered without a name.</summary>
    [Fact]
    public async Task UndecryptableNameAsksForTheRootWhole()
    {
        var drive = Tree();
        drive.Add(File("vol~x", "vol~docs", null, "vol~x~r1", 1));
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~x", "vol~docs"));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        Assert.Equal(EventLogChangeType.Skipped, Assert.Single(Assert.Single(batches).Entries).ChangeType);
    }

    /// <summary>A long feed is delivered in bounded batches, each recording the cursor of its own last change.</summary>
    [Fact]
    public async Task LongFeedIsDeliveredInBoundedBatches()
    {
        var drive = Tree();
        drive.Feed.AddRange(Enumerable.Range(1, 150).Select(index => new DriveChange($"e{index}", DriveChangeKind.NodeUpdated, "vol~a", Root)));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        Assert.Equal([100, 50], batches.Select(batch => batch.Entries.Count));
        batches[0].ConsiderEventsProcessed();
        Assert.Equal("e100", store.Get<string>(RemoteEventLog.CursorKey));
        batches[1].ConsiderEventsProcessed();
        Assert.Equal("e150", store.Get<string>(RemoteEventLog.CursorKey));
    }

    /// <summary>
    /// Each difference handed over is read by identity and delivered as the entry a feed change about the same node gives:
    /// a node added beneath the root as changed with its path, a node in Trash as deleted with its path, a node now beneath
    /// a top folder that is not the root as moved out, and a node Proton no longer returns as deleted under the folder it
    /// was seen in. The batch records no cursor and asks for no whole read.
    /// </summary>
    [Fact]
    public async Task AHandOverDeliversEachIdentityAsTheEntryAFeedChangeAboutItGives()
    {
        var drive = Tree();
        drive.Add(File("vol~new", "vol~docs", "new.txt", "vol~new~r1", 3));
        drive.Remove("vol~a");
        drive.Add(File("vol~a", Root, "a.txt", "vol~a~r1", 4) with { IsTrashed = true });
        drive.Add(Folder("vol~elsewhere", null, "elsewhere"));
        drive.Remove("vol~d");
        drive.Add(File("vol~d", "vol~outside", "d.txt", "vol~d~r1", 2));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        log.HandOver(
        [
            new VerifierCandidate("vol~new", "vol~docs", VerifierCandidateKind.OnProtonOnly),
            new VerifierCandidate("vol~a", Root, VerifierCandidateKind.InEngineOnly),
            new VerifierCandidate("vol~d", "vol~deep", VerifierCandidateKind.InEngineOnly),
            new VerifierCandidate("vol~gone", "vol~docs", VerifierCandidateKind.InEngineOnly),
        ]);
        await log.GetEventsAsync();

        var batch = Assert.Single(batches);
        Assert.Equal(
            new (EventLogChangeType, string?, string?, string?)[]
            {
                (EventLogChangeType.ChangedOrMoved, "vol~new", "vol~docs", "docs/new.txt"),
                (EventLogChangeType.Deleted, "vol~a", Root, "a.txt"),
                (EventLogChangeType.DeletedOrMovedFrom, "vol~d", "vol~outside", null),
                (EventLogChangeType.Deleted, "vol~gone", "vol~docs", null),
            },
            batch.Entries.Select(entry => (entry.ChangeType, entry.Id, entry.ParentId, entry.Path)));
        Assert.Equal(0, log.AwaitingHandOver);
        batch.ConsiderEventsProcessed();
        Assert.Equal("e0", store.Get<string>(RemoteEventLog.CursorKey));
        Assert.Null(store.Get<string>(RemoteEventLog.WholeReadKey));
        Assert.Null(log.Problem);
    }

    /// <summary>A difference whose name Proton cannot read is dropped, never delivered as a request to read the root whole.</summary>
    [Fact]
    public async Task AHandOverNeverAsksForAWholeReadForANameItCannotRead()
    {
        var drive = Tree();
        drive.Add(File("vol~x", Root, null, "vol~x~r1", 1));
        var (log, store, batches) = EventLog(drive, cursor: "e0");

        log.HandOver([new VerifierCandidate("vol~x", Root, VerifierCandidateKind.OnProtonOnly)]);
        await log.GetEventsAsync();

        Assert.Empty(batches.SelectMany(batch => batch.Entries));
        Assert.Equal(0, log.AwaitingHandOver);
        Assert.Null(store.Get<string>(RemoteEventLog.WholeReadKey));
        Assert.Null(log.Problem);
    }

    /// <summary>Nothing is handed over in a reading whose feed stopped on a problem; it is delivered once the feed reads to the present.</summary>
    [Fact]
    public async Task NothingIsHandedOverWhileTheFeedHasAProblem()
    {
        var drive = Tree();
        drive.Add(File("vol~new", Root, "new.txt", "vol~new~r1", 3));
        drive.FeedFailure = new IOException("unreachable");
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        log.HandOver([new VerifierCandidate("vol~new", Root, VerifierCandidateKind.OnProtonOnly)]);

        await log.GetEventsAsync();
        Assert.NotNull(log.Problem);
        Assert.Empty(batches);
        Assert.Equal(1, log.AwaitingHandOver);

        drive.FeedFailure = null;
        await log.GetEventsAsync();
        Assert.Equal("vol~new", Assert.Single(Assert.Single(batches).Entries).Id);
        Assert.Equal(0, log.AwaitingHandOver);
    }

    /// <summary>A hand-over waits behind a whole read delivered in the same reading, and goes at the next one.</summary>
    [Fact]
    public async Task AHandOverWaitsBehindAWholeReadDeliveredInTheSameReading()
    {
        var drive = Tree();
        drive.Add(File("vol~new", Root, "new.txt", "vol~new~r1", 3));
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.ContinuityLost));
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        log.HandOver([new VerifierCandidate("vol~new", Root, VerifierCandidateKind.OnProtonOnly)]);

        await log.GetEventsAsync();

        Assert.Contains(batches.SelectMany(batch => batch.Entries), entry => entry.ChangeType == EventLogChangeType.Skipped);
        Assert.DoesNotContain(batches.SelectMany(batch => batch.Entries), entry => entry.Id == "vol~new");
        Assert.Equal(1, log.AwaitingHandOver);
    }

    /// <summary>A hand-over whose nodes cannot be read is kept for the next reading, and the feed's own state is left as it was.</summary>
    [Fact]
    public async Task AHandOverWhoseNodesCannotBeReadIsKept()
    {
        var drive = Tree();
        drive.Add(File("vol~new", Root, "new.txt", "vol~new~r1", 3));
        drive.Unreadable = "vol~new";
        var (log, _, batches) = EventLog(drive, cursor: "e0");
        log.HandOver([new VerifierCandidate("vol~new", Root, VerifierCandidateKind.OnProtonOnly)]);

        await log.GetEventsAsync();
        Assert.Empty(batches);
        Assert.Equal(1, log.AwaitingHandOver);
        Assert.Null(log.Problem);

        drive.Unreadable = null;
        await log.GetEventsAsync();
        Assert.Equal("vol~new", Assert.Single(Assert.Single(batches).Entries).Id);
    }

    /// <summary>A flood of differences is delivered in batches of at most a hundred, none of which records a cursor.</summary>
    [Fact]
    public async Task AHandOverIsDeliveredInBatchesOfAtMostAHundred()
    {
        var drive = Tree();
        var differences = new List<VerifierCandidate>();
        for (var index = 0; index < 250; index++)
        {
            drive.Add(File($"vol~n{index}", Root, $"n{index}.txt", $"vol~n{index}~r1", 1));
            differences.Add(new VerifierCandidate($"vol~n{index}", Root, VerifierCandidateKind.OnProtonOnly));
        }

        var (log, store, batches) = EventLog(drive, cursor: "e0");
        log.HandOver(differences);
        await log.GetEventsAsync();

        Assert.Equal([100, 100, 50], batches.Select(batch => batch.Entries.Count));
        foreach (var batch in batches)
        {
            batch.ConsiderEventsProcessed();
        }

        Assert.Equal("e0", store.Get<string>(RemoteEventLog.CursorKey));
        Assert.Equal(0, log.AwaitingHandOver);
    }

    private static (RemoteEventLog Log, MemoryProperties Store, List<EventLogEntriesReceivedEventArgs<string>> Batches) EventLog(IDriveNodes drive, string? cursor = null, FolderPlacements? placements = null)
    {
        var store = new MemoryProperties();
        if (cursor is not null)
        {
            store.Set(RemoteEventLog.CursorKey, cursor);
        }

        var log = new RemoteEventLog(drive, Root, volumeId: 3, placements);
        var batches = new List<EventLogEntriesReceivedEventArgs<string>>();
        log.LogEntriesReceived += (_, batch) => batches.Add(batch);
        log.UseCursorStore(store, store);
        log.Enable();
        return (log, store, batches);
    }

    /// <summary>The engine's property store, held in memory.</summary>
    private sealed class MemoryProperties : IPropertyRepository
    {
        private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);

        public IEnumerable<string> GetKeys() => _values.Keys;

        public T? Get<T>(string key) => _values.TryGetValue(key, out var value) ? (T)value : default;

        public void Set<T>(string key, T? value)
        {
            if (value is null)
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = value;
            }
        }
    }
}
