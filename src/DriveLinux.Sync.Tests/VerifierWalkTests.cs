using System.Globalization;
using DriveLinux.Local;
using DriveLinux.Testing;
using Microsoft.Data.Sqlite;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The verifier's walk of a root's remote folder through the production engine and the synthetic remote: what each
/// listing's comparison with the engine's remote store finds, what it counts as a gap or a wait, how its place outlasts a
/// stop, a crash, an epoch and a removal, how its differences are read again and handed over, and how the loop driving
/// every root's walk yields, waits, backs off and begins again.
/// </summary>
public sealed class VerifierWalkTests
{
    /// <summary>The most steps a walk is given in these tests, so a walk that never finishes fails rather than hangs.</summary>
    private const int StepBound = 200;

    /// <summary>
    /// A walk of a root whose engine holds Proton's tree finds nothing, through a folder the root's rules exclude and names
    /// the engine ignores that Proton holds, even after a whole read has shown the engine all of them; it lists every
    /// folder once and finishes.
    /// </summary>
    [Fact]
    public async Task AWalkOfARootTheEngineHoldsWholeFindsNothing()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "docs/b.txt", Content("b", 1));
        world.Write("r", "docs/deep/c.txt", Content("c", 1));
        world.Write("r", "docs/deep/deeper/d.txt", Content("d", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await SetExclusionsAsync(world, root, ["build"]);
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "e.tmp", Content("e", 1));
        tree.File(tree.FindPath(tree.Root, "docs")!, "~$f.docx", Content("f", 1));
        tree.File(tree.Folder(tree.Root, "ProtonDriveTemp"), "inner.txt", Content("g", 1));
        tree.File(tree.Folder(tree.Root, "build"), "y.bin", Content("y", 1));
        await ReconcileAsync(world, root);

        var place = await WalkAsync(world, root);

        Assert.Equal(4, place.Listed);
        Assert.Empty(place.Candidates());
        Assert.Empty(place.Reasons());
        Assert.Empty(place.StandingGaps());
        Assert.NotNull(place.FinishedAt);
    }

    /// <summary>
    /// Each change made on Proton with no feed entry is a candidate, found in the folder it shows in first: an object added,
    /// one removed, one renamed, a file given a new revision, a file moved to another folder, a folder removed and a
    /// folder added. A folder on one side alone is the candidate itself and is not descended into.
    /// </summary>
    [Fact]
    public async Task EachKindOfDifferenceFoundOnProtonWithNoFeedEntryIsACandidate()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        foreach (var name in new[] { "keep.txt", "gone.txt", "renamed.txt", "edited.txt", "moving.txt", "docs/inner.txt", "away/file.txt" })
        {
            world.Write("r", name, Content(name, 1));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        var docs = tree.FindPath(tree.Root, "docs")!;
        var added = tree.File(tree.Root, "new.txt", Content("new", 1));
        var gone = tree.FindPath(tree.Root, "gone.txt")!;
        tree.Remove(gone);
        var renamed = tree.FindPath(tree.Root, "renamed.txt")!;
        tree.Move(renamed, tree.Root, "renamed-again.txt");
        var edited = tree.FindPath(tree.Root, "edited.txt")!;
        tree.Write(edited, Content("edited", 2));
        var moving = tree.FindPath(tree.Root, "moving.txt")!;
        tree.Move(moving, docs, "moving.txt");
        var away = tree.FindPath(tree.Root, "away")!;
        tree.Remove(away);
        var fresh = tree.Folder(tree.Root, "fresh");
        tree.File(fresh, "inside.txt", Content("inside", 1));

        var place = await WalkAsync(world, root);

        var rootId = tree.Root.Id;
        Assert.Equal(
            new[]
            {
                new VerifierCandidate(added.Id, rootId, VerifierCandidateKind.OnProtonOnly),
                new VerifierCandidate(gone.Id, rootId, VerifierCandidateKind.InEngineOnly),
                new VerifierCandidate(renamed.Id, rootId, VerifierCandidateKind.Differs),
                new VerifierCandidate(edited.Id, rootId, VerifierCandidateKind.Differs),
                new VerifierCandidate(moving.Id, rootId, VerifierCandidateKind.InEngineOnly),
                new VerifierCandidate(away.Id, rootId, VerifierCandidateKind.InEngineOnly),
                new VerifierCandidate(fresh.Id, rootId, VerifierCandidateKind.OnProtonOnly),
            }.OrderBy(candidate => candidate.Id, StringComparer.Ordinal),
            place.Candidates().OrderBy(candidate => candidate.Id, StringComparer.Ordinal));
        Assert.Equal(2, place.Listed);
        Assert.Empty(place.Reasons());
    }

    /// <summary>
    /// The comparison takes an object of one identity whose kind differs as a candidate, and compares revisions of files
    /// alone, since a folder carries none.
    /// </summary>
    [Fact]
    public void AnObjectWhoseKindDiffersIsACandidateAndAFoldersRevisionIsNotCompared()
    {
        List<NodeInfo<string>> listed =
        [
            NodeInfo<string>.Directory().WithId("x").WithName("x"),
            NodeInfo<string>.Directory().WithId("d").WithName("d").WithRevisionId("r1"),
            NodeInfo<string>.File().WithId("y").WithName("y").WithRevisionId("r2"),
        ];
        List<EngineRemoteChild> held =
        [
            new("x", "x", IsDirectory: false, "r"),
            new("d", "d", IsDirectory: true, "r9"),
            new("y", "y", IsDirectory: false, "r2"),
        ];

        Assert.Equal([new VerifierCandidate("x", "f", VerifierCandidateKind.Differs)], RemoteVerifier.Compare("f", listed, held));
    }

    /// <summary>
    /// A folder Proton cannot list faithfully is a gap and never a candidate: what Proton holds inside it is not found,
    /// its subfolders are not listed, and after its third try it stands as a gap of the walk, which still finishes.
    /// </summary>
    [Fact]
    public async Task AFolderProtonCannotListFaithfullyIsAGapNeverACandidate()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "bad/b.txt", Content("b", 1));
        world.Write("r", "bad/sub/c.txt", Content("c", 1));
        world.Write("r", "good/d.txt", Content("d", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var bad = tree.FindPath(tree.Root, "bad")!;
        tree.File(bad, "new.txt", Content("new", 1));
        world.RemoteClient(root).FailListingPartway = (path, _) => path == "bad" ? FileSystemErrorCode.IntegrityFailure : null;

        var steps = new List<VerifierStepResult>();
        var place = await WalkAsync(world, root, steps);

        Assert.Equal(3, steps.Count(step => step == new VerifierStepResult(VerifierStep.Gap, bad.Id, VerifierGapReason.Unfaithful)));
        Assert.Equal([new StandingGap(bad.Id, "bad", VerifierGapReason.Unfaithful)], place.StandingGaps());
        Assert.Empty(place.Candidates());
        Assert.Equal(2, place.Listed);
        Assert.Equal(3, place.Reasons()[VerifierGapReason.Unfaithful]);
    }

    /// <summary>
    /// A rate limit, a network failure, the remote offline, a server failure and a timeout each leave the folder where it is
    /// with no try spent, counted by reason; once Proton answers, the folder is listed and what it holds is found.
    /// </summary>
    [Fact]
    public async Task ARateLimitOrAFailureOfTheLinkWaitsAtTheFolderWithNoTrySpent()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "f/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var added = tree.File(folder, "new.txt", Content("new", 1));
        var failures = new Queue<FileSystemErrorCode>([FileSystemErrorCode.RateLimited, FileSystemErrorCode.NetworkError, FileSystemErrorCode.Offline, FileSystemErrorCode.ServerError, FileSystemErrorCode.TimedOut]);
        world.RemoteClient(root).FailListingPartway = (path, returned) => path == "f" && returned == 0 && failures.TryDequeue(out var code) ? code : null;

        var steps = new List<VerifierStepResult>();
        var place = await WalkAsync(world, root, steps);

        Assert.Equal(
            [VerifierGapReason.RateLimited, VerifierGapReason.NetworkFailure, VerifierGapReason.NetworkFailure, VerifierGapReason.ServerFailure, VerifierGapReason.ServerFailure],
            steps.Where(step => step.Step == VerifierStep.Wait).Select(step => step.Reason!.Value));
        Assert.Empty(place.StandingGaps());
        Assert.Equal(2, place.Listed);
        Assert.Equal([new VerifierCandidate(added.Id, folder.Id, VerifierCandidateKind.OnProtonOnly)], place.Candidates());
        Assert.Equal(1, place.Reasons()[VerifierGapReason.RateLimited]);
        Assert.Equal(2, place.Reasons()[VerifierGapReason.NetworkFailure]);
        Assert.Equal(2, place.Reasons()[VerifierGapReason.ServerFailure]);
    }

    /// <summary>
    /// A listing that fails in a way no other reason names is a gap of the reason other carrying the failure's own text, and
    /// the loop driving the walk writes it to the service's log with the root and the folder's identity, so what stopped
    /// it can be read afterwards; a gap of a named reason carries none.
    /// </summary>
    [Fact]
    public async Task AListingThatFailsOtherwiseIsLoggedWithItsError()
    {
        await using var world = new DriverWorld();
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = log.Enqueue;
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "f/b.txt", Content("b", 1));
        world.Write("r", "g/c.txt", Content("c", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var failing = new System.Collections.Concurrent.ConcurrentDictionary<string, FileSystemErrorCode>(StringComparer.Ordinal)
        {
            ["f"] = FileSystemErrorCode.Unknown,
            ["g"] = FileSystemErrorCode.IntegrityFailure,
        };
        world.RemoteClient(root).FailListingPartway = (path, returned) => returned == 0 && failing.TryRemove(path, out var code) ? code : null;
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
        await WaitUntilAsync(() => place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.True(failing.IsEmpty);
        var line = Assert.Single(log, line => line.Contains("stopped for the reason other", StringComparison.Ordinal));
        Assert.Equal($"root {root.Id} {world.RootPath("r")}: the walk's listing of folder {folder.Id} stopped for the reason other: Synthetic Unknown", line);
        Assert.Equal(1, place.Reasons()[VerifierGapReason.Other]);
        Assert.Equal(1, place.Reasons()[VerifierGapReason.Unfaithful]);
        Assert.Empty(place.StandingGaps());
    }

    /// <summary>
    /// While the account's session has ended the walk lists nothing and waits; once a session is back it walks on. And when
    /// Proton cannot find the root's own folder, which the driver's own check of the root answers, the walk waits rather
    /// than taking the root for a candidate.
    /// </summary>
    [Fact]
    public async Task AnEndedSessionOrAMissingRootWaitsWithoutACandidate()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var verifier = world.Driver!.VerifierFor(root.Id)!;
        var client = world.RemoteClient(root);
        var rootId = world.RemoteTree(root).Root.Id;

        world.Session.Ended = "signed out";
        var listings = client.Calls.GetValueOrDefault("EnumerateAsync");
        Assert.Equal(new VerifierStepResult(VerifierStep.Wait, rootId, VerifierGapReason.SessionEnded), await verifier.StepAsync(Cancel));
        Assert.Equal(listings, client.Calls.GetValueOrDefault("EnumerateAsync"));
        world.Session.Ended = null;

        client.Condition = RootCondition.Absent;
        Assert.Equal(new VerifierStepResult(VerifierStep.Wait, rootId, VerifierGapReason.RootNotFound), await verifier.StepAsync(Cancel));
        client.Condition = RootCondition.Available;

        var place = await WalkAsync(world, root);
        Assert.Equal(1, place.Listed);
        Assert.Empty(place.Candidates());
        Assert.Empty(place.StandingGaps());
    }

    /// <summary>
    /// A folder queued while the engine held it, which the engine's store no longer holds when it is listed, is a gap and
    /// never a candidate, here with a remote that still answers a trashed folder's listing by its identity.
    /// </summary>
    [Fact]
    public async Task AFolderTheEnginesStoreNoLongerHoldsIsAGap()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "f/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var verifier = world.Driver!.VerifierFor(root.Id)!;
        Assert.Equal(VerifierStep.Listed, (await verifier.StepAsync(Cancel)).Step);

        world.WebDelete(root, "f");
        await SettleAsync(world);
        world.RemoteClient(root).ServesTrashedNodes = true;
        var place = await WalkAsync(world, root);

        Assert.Equal([new StandingGap(folder.Id, "f", VerifierGapReason.FolderNotHeld)], place.StandingGaps());
        Assert.Empty(place.Candidates());
        Assert.Equal(1, place.Listed);
    }

    /// <summary>
    /// A folder queued from its parent's listing that Proton reports gone when it comes to be listed is a candidate by its
    /// own identity, found in that parent, and the walk is finished with it: nothing beneath it is listed or found, nothing
    /// counts as a gap or a wait, and the walk finishes.
    /// </summary>
    [Fact]
    public async Task AFolderProtonReportsGoneWhenItIsListedIsACandidateByItsIdentity()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "f/b.txt", Content("b", 1));
        world.Write("r", "f/sub/c.txt", Content("c", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        await StepAsync(world, root, 1);
        Assert.Equal(folder.Id, world.Driver!.VerifierFor(root.Id)!.Place.Next()!.Id);

        tree.Remove(folder);
        var steps = new List<VerifierStepResult>();
        var place = await WalkAsync(world, root, steps);

        Assert.Equal([new VerifierStepResult(VerifierStep.Listed, folder.Id), new VerifierStepResult(VerifierStep.Finished)], steps);
        Assert.Equal([new VerifierCandidate(folder.Id, tree.Root.Id, VerifierCandidateKind.FolderGone)], place.Candidates());
        Assert.Empty(place.Reasons());
        Assert.Empty(place.StandingGaps());
        Assert.Equal(2, place.Listed);
        Assert.NotNull(place.FinishedAt);
    }

    /// <summary>
    /// A candidate is not read again until a pass of the root has ended since it was found: read again with the end of the
    /// pass before the walk, nothing is read and it stays as it was found.
    /// </summary>
    [Fact]
    public async Task ACandidateIsNotReadAgainBeforeAPassHasEndedSinceItWasFound()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        var before = (await SettleAsync(world)).PassEndedAt!.Value;
        var tree = world.RemoteTree(root);
        var added = tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = await WalkAsync(world, root);

        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(before, Cancel);

        Assert.Equal(new VerifierReadAgain(0, 0, 0, 0), outcome);
        Assert.Equal([new VerifierCandidate(added.Id, tree.Root.Id, VerifierCandidateKind.OnProtonOnly)], place.Candidates());
        Assert.Empty(place.Ready());
    }

    /// <summary>
    /// A candidate both sides still differ on once a pass has ended since it was found waits to be handed over, with the
    /// folder it was seen in.
    /// </summary>
    [Fact]
    public async Task ACandidateStillStandingWaitsToBeHandedOverWithTheFolderItWasSeenIn()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var added = tree.File(folder, "new.txt", Content("new", 1));
        var place = await WalkAsync(world, root);
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;

        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);

        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), outcome);
        Assert.Equal([new VerifierCandidate(added.Id, folder.Id, VerifierCandidateKind.OnProtonOnly)], place.Ready());
    }

    /// <summary>A candidate the engine's own work has settled, here a whole read that brought it the object, is dropped.</summary>
    [Fact]
    public async Task ACandidateTheEnginesOwnWorkSettledIsDropped()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = await WalkAsync(world, root);
        await ReconcileAsync(world, root);
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;

        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);

        Assert.Equal(new VerifierReadAgain(1, 0, 0, 0), outcome);
        Assert.Empty(place.Candidates());
    }

    /// <summary>A candidate the feed has settled since it was found, here a deletion the feed reported late, is dropped.</summary>
    [Fact]
    public async Task ACandidateTheFeedSettledIsDropped()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f/b.txt", Content("b", 1));
        world.Write("r", "f/c.txt", Content("c", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var gone = tree.FindPath(folder, "b.txt")!;
        tree.Remove(gone);
        var place = await WalkAsync(world, root);
        Assert.Equal([new VerifierCandidate(gone.Id, folder.Id, VerifierCandidateKind.InEngineOnly)], place.Candidates());

        world.Events(root).Push(new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = gone.Id, ParentId = folder.Id });
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;
        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);

        Assert.Equal(new VerifierReadAgain(1, 0, 0, 0), outcome);
        Assert.Empty(place.Candidates());
    }

    /// <summary>A candidate whose reading fails is kept for the next try, neither dropped nor handed over.</summary>
    [Fact]
    public async Task ACandidateWhoseReadingFailsIsKept()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var added = tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = await WalkAsync(world, root);
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;
        world.Inspector(root).NodesUnreadable = true;

        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);

        Assert.Equal(new VerifierReadAgain(0, 0, 0, 1), outcome);
        Assert.Equal([new VerifierCandidate(added.Id, tree.Root.Id, VerifierCandidateKind.OnProtonOnly)], place.Candidates());
        Assert.Empty(place.Ready());
    }

    /// <summary>
    /// A candidate whose name Proton cannot read is counted as an unfaithful listing and leaves the walk's findings: it is
    /// never handed over, and never asks for a whole read.
    /// </summary>
    [Fact]
    public async Task ACandidateWhoseNameCannotBeReadIsAGapNeverAHandOver()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var added = tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = await WalkAsync(world, root);
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;
        world.Inspector(root).NameUnreadableFor = id => id == added.Id;
        var requested = world.Events(root).WholeReadsRequested;

        var outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);

        Assert.Equal(new VerifierReadAgain(0, 1, 0, 0), outcome);
        Assert.Empty(place.Candidates());
        Assert.Equal(1, place.Reasons()[VerifierGapReason.Unfaithful]);
        Assert.Equal(requested, world.Events(root).WholeReadsRequested);
    }

    /// <summary>
    /// Each kind of change made on Proton with no feed entry, found by a walk and handed over once a pass has ended, brings
    /// the engine to the tree a whole read brings it to: the local tree matches Proton's, and the reading after the next
    /// pass finds both sides agreeing on every one, so nothing is left in the place and nothing is handed over twice.
    /// </summary>
    [Fact]
    public async Task EachKindOfDifferenceHandedOverBringsTheRootToWhatAWholeReadBrings()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        foreach (var name in new[] { "keep.txt", "gone.txt", "renamed.txt", "edited.txt", "moving.txt", "docs/inner.txt", "away/file.txt" })
        {
            world.Write("r", name, Content(name, 1));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var docs = tree.FindPath(tree.Root, "docs")!;
        tree.File(tree.Root, "new.txt", Content("new", 1));
        tree.Remove(tree.FindPath(tree.Root, "gone.txt")!);
        tree.Move(tree.FindPath(tree.Root, "renamed.txt")!, tree.Root, "renamed-again.txt");
        tree.Write(tree.FindPath(tree.Root, "edited.txt")!, Content("edited", 2));
        tree.Move(tree.FindPath(tree.Root, "moving.txt")!, docs, "moving.txt");
        tree.Remove(tree.FindPath(tree.Root, "away")!);
        tree.File(tree.Folder(tree.Root, "fresh"), "inside.txt", Content("inside", 1));

        var place = await WalkAsync(world, root);
        await SettleAsync(world);
        var outcome = await world.Driver!.HandOverAsync(root.Id, Cancel);
        await SettleAsync(world);
        Assert.Equal(7, place.Candidates().Count);
        var confirmed = await world.Driver.HandOverAsync(root.Id, Cancel);

        Assert.Equal(new VerifierReadAgain(0, 0, 7, 0), outcome);
        Assert.Equal(new VerifierReadAgain(7, 0, 0, 0), confirmed);
        Assert.Equal(7, place.HandedOver);
        Assert.Empty(place.Candidates());
        Assert.Equal(tree.Snapshot(), world.LocalSnapshot("r"));
    }

    /// <summary>A difference the feed settles before it is read again is never handed over.</summary>
    [Fact]
    public async Task ADifferenceSettledBeforeItIsReadAgainIsNeverHandedOver()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "f")!;
        var gone = tree.FindPath(folder, "b.txt")!;
        tree.Remove(gone);
        var place = await WalkAsync(world, root);
        world.Events(root).Push(new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = gone.Id, ParentId = folder.Id });
        await SettleAsync(world);

        var outcome = await world.Driver!.HandOverAsync(root.Id, Cancel);
        await SettleAsync(world);

        Assert.Equal(new VerifierReadAgain(1, 0, 0, 0), outcome);
        Assert.Equal(0, place.HandedOver);
        Assert.Equal(0, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// A deletion handed over reaches the local tree only once the deletion guard can confirm it against Proton: while
    /// Proton cannot be read the guard holds it and the file stays, and once it can, the file goes.
    /// </summary>
    [Fact]
    public async Task AHandedOverDeletionWaitsForTheDeletionGuardsConfirmation()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f/b.txt", Content("b", 1));
        world.Write("r", "f/c.txt", Content("c", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.Remove(tree.FindPath(tree.Root, "f/b.txt")!);
        await WalkAsync(world, root);
        await SettleAsync(world);
        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), await world.Driver!.HandOverAsync(root.Id, Cancel));

        world.Inspector(root).Unreadable = true;
        await world.PassAsync();
        await world.PassAsync();
        Assert.True(world.LocalSnapshot("r").ContainsKey("f/b.txt"));

        world.Inspector(root).Unreadable = false;
        await SettleAsync(world);
        Assert.Equal(tree.Snapshot(), world.LocalSnapshot("r"));
    }

    /// <summary>A flood of differences is handed over in batches of at most a hundred, and every one reaches the local tree.</summary>
    [Fact]
    public async Task AFloodOfDifferencesIsHandedOverInBoundedBatches()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        for (var index = 0; index < 250; index++)
        {
            tree.File(tree.Root, $"n{index}.txt", Content($"n{index}", 1));
        }

        var place = await WalkAsync(world, root);
        await SettleAsync(world);
        var outcome = await world.Driver!.HandOverAsync(root.Id, Cancel);
        await SettleAsync(world);

        Assert.Equal(new VerifierReadAgain(0, 0, 250, 0), outcome);
        Assert.Equal(3, world.Events(root).HandOverBatches);
        Assert.Equal(250, place.HandedOver);
        Assert.Equal(tree.Snapshot(), world.LocalSnapshot("r"));

        Assert.Equal(new VerifierReadAgain(250, 0, 0, 0), await world.Driver.HandOverAsync(root.Id, Cancel));
        Assert.Empty(place.Candidates());
        Assert.Equal(3, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// A local edit made after a difference about the same file was found is never overridden by its hand-over: the local
    /// bytes are still in the root once the hand-over has settled.
    /// </summary>
    [Fact]
    public async Task ALocalEditMadeMeanwhileIsNeverOverriddenByAHandOver()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "e.txt", Content("e", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.Write(tree.FindPath(tree.Root, "e.txt")!, Content("remote", 2));
        await WalkAsync(world, root);
        await SettleAsync(world);
        var local = Content("local", 3);
        world.Write("r", "e.txt", local);

        await world.Driver!.HandOverAsync(root.Id, Cancel);
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
        }

        Assert.Contains(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(local)), world.LocalSnapshot("r").Values);
    }

    /// <summary>
    /// A deletion handed over for a file edited locally since the walk found it is settled as a feed deletion is: the web
    /// deletion holds, and the deletion guard keeps the local bytes in the recovery area with a conflict to decide, where
    /// without it the engine would restore the edited file and undo the deletion.
    /// </summary>
    [Fact]
    public async Task ALocalEditMadeMeanwhileIsKeptWhenAHandedOverDeletionReachesIt()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f/e.txt", Content("e", 1));
        world.Write("r", "f/other.txt", Content("o", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.Remove(tree.FindPath(tree.Root, "f/e.txt")!);
        await WalkAsync(world, root);
        await SettleAsync(world);
        var local = Content("local", 2);
        world.Write("r", "f/e.txt", local);

        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), await world.Driver!.HandOverAsync(root.Id, Cancel));
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
        }

        Assert.False(world.LocalSnapshot("r").ContainsKey("f/e.txt"));
        var kept = Directory.EnumerateFiles(Path.Combine(world.RootPath("r"), RecoveryArea.FolderName), "*", SearchOption.AllDirectories)
            .Select(path => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        Assert.Contains(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(local)), kept);
        Assert.Contains(world.Driver.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == DeletionGuard.ConflictKind);
    }

    /// <summary>Reading candidates again inside a pass's attribution counts none of its reads of Proton for that pass.</summary>
    [Fact]
    public async Task ReadingCandidatesAgainCountsForNoPass()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        await WalkAsync(world, root);
        var ended = (await SettleAsync(world)).PassEndedAt!.Value;

        var counters = new WorkCounters();
        VerifierReadAgain outcome;
        using (WorkLedger.Attribute(counters))
        {
            outcome = await world.Driver!.VerifierFor(root.Id)!.ReadAgainAsync(ended, Cancel);
        }

        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), outcome);
        Assert.Equal(0, counters[WorkKind.RemoteInspections]);
    }

    /// <summary>A walk stepped inside a pass's attribution counts none of its listings for that pass.</summary>
    [Fact]
    public async Task AWalksListingsCountForNoPass()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "f/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);

        var counters = new WorkCounters();
        VerifierPlace place;
        using (WorkLedger.Attribute(counters))
        {
            place = await WalkAsync(world, root);
        }

        Assert.Equal(2, place.Listed);
        Assert.Equal(0, counters[WorkKind.RemoteListings]);
        Assert.Equal(0, counters[WorkKind.RemoteRequests]);
    }

    /// <summary>
    /// A walk leaves the record of excluded objects that status reads as the engine's own listings left it: an excluded
    /// folder Proton removes with no feed entry stays in status until the engine reads that folder's parent again, whatever
    /// the walk's listing of the parent showed.
    /// </summary>
    [Fact]
    public async Task AWalkLeavesTheRecordOfExcludedObjectsAsTheEngineLeftIt()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await SetExclusionsAsync(world, root, ["build"]);
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var build = tree.Folder(tree.Root, "build");
        tree.File(build, "y.bin", Content("y", 1));
        await ReconcileAsync(world, root);
        Assert.Contains(new CoverageGap("build", CoverageGapKind.Excluded), (await SettleAsync(world)).Coverage);

        tree.Remove(build);
        await WalkAsync(world, root);

        Assert.Contains(new CoverageGap("build", CoverageGapKind.Excluded), (await SettleAsync(world)).Coverage);
    }

    /// <summary>
    /// The walk keeps its place across a clean stop and a crash at the listing of a folder: after each it lists on from
    /// where it was, so every folder reaches Proton exactly once, the one whose listing the crash cut off once the walk
    /// restarts. A walk that began afresh would list the folders before the stop again.
    /// </summary>
    [Fact]
    public async Task TheWalkKeepsItsPlaceAcrossAStopAndACrash()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        for (var folder = 1; folder <= 6; folder++)
        {
            world.Write("r", $"f{folder}/a.txt", Content($"f{folder}", 1));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);
        var listed = new List<string>();
        world.RemoteClient(root).FailListingPartway = (path, returned) =>
        {
            if (returned == 0)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }

            return null;
        };

        await StepAsync(world, root, 3);
        await world.RestartDriverAsync();
        await StepAsync(world, root, 2);
        var underWay = world.Driver!.VerifierFor(root.Id)!.Place.Next()!.Path;
        world.CrashWhen = point => point == $"remote:enumerate:before:{underWay}";
        await world.Driver.VerifierFor(root.Id)!.StepAsync(Cancel);
        await world.RestartAfterCrashAsync();
        var place = await WalkAsync(world, root);

        Assert.Equal(7, place.Listed);
        Assert.Equal(["f1", "f2", "f3", "f4", "f5", "f6"], listed.Where(path => path.Length > 0).Order(StringComparer.Ordinal));
        Assert.Contains(underWay, listed);
        Assert.Empty(place.Candidates());
    }

    /// <summary>A place whose walk began more than seven days ago is set aside at the start and a fresh walk begins at the root.</summary>
    [Fact]
    public Task APlaceWhoseWalkBeganOverSevenDaysAgoStartsAfresh() => PlaceStartsAfreshAsync("old");

    /// <summary>A place of another epoch of the root is set aside at the start and a fresh walk begins at the root.</summary>
    [Fact]
    public Task APlaceOfAnotherEpochStartsAfresh() => PlaceStartsAfreshAsync("epoch");

    /// <summary>
    /// A place that cannot be read is set aside at the start and a fresh walk begins at the root, while the state
    /// directory's checks leave the engine's stores and the root as they were.
    /// </summary>
    [Fact]
    public Task AnUnreadablePlaceStartsAfreshAndLeavesTheEnginesStoresAlone() => PlaceStartsAfreshAsync("damaged");

    /// <summary>A place a newer build wrote is set aside at the start and a fresh walk begins at the root.</summary>
    [Fact]
    public Task APlaceFromANewerBuildStartsAfresh() => PlaceStartsAfreshAsync("newer");

    /// <summary>A place an older build wrote is set aside at the start and a fresh walk begins at the root, rather than read under a schema it lacks.</summary>
    [Fact]
    public Task APlaceFromAnOlderBuildStartsAfresh() => PlaceStartsAfreshAsync("older");

    /// <summary>A place whose walk carries no start that can be read is set aside at the start and a fresh walk begins at the root.</summary>
    [Fact]
    public Task APlaceWhoseWalkStartCannotBeReadStartsAfresh() => PlaceStartsAfreshAsync("start");

    /// <summary>
    /// Walks two folders, stops the driver, puts the fault named into the place's store, starts again and requires a fresh
    /// walk at the root with the root's state otherwise untouched: no notice of a rebuilt state and nothing quarantined.
    /// The faults: a walk begun eight days ago, another epoch, a start that is not a time, a schema version one before or
    /// one past this build's, and bytes that are no database.
    /// </summary>
    private static async Task PlaceStartsAfreshAsync(string fault)
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "f2/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await StepAsync(world, root, 2);
        await world.StopDriverAsync();

        var store = Path.Combine(world.StateDirectory, "roots", root.Id.ToString(CultureInfo.InvariantCulture), VerifierPlace.FileName);
        if (fault == "damaged")
        {
            File.Delete(store + "-wal");
            File.Delete(store + "-shm");
            File.WriteAllBytes(store, Content("not a database", 1));
        }
        else
        {
            using var connection = new SqliteConnection(SqliteConnections.For(store, SqliteOpenMode.ReadWrite));
            connection.Open();
            using var command = connection.CreateCommand();
            (command.CommandText, var value) = fault switch
            {
                "old" => ("UPDATE walk SET began_at = $value", DateTimeOffset.UtcNow.AddDays(-8).ToString("O", CultureInfo.InvariantCulture)),
                "epoch" => ("UPDATE walk SET epoch = $value", "another-epoch"),
                "start" => ("UPDATE walk SET began_at = $value", "not a time"),
                "older" => ($"PRAGMA user_version = {VerifierPlace.SchemaVersion - 1}", string.Empty),
                _ => ($"PRAGMA user_version = {VerifierPlace.SchemaVersion + 1}", string.Empty),
            };
            if (value.Length > 0)
            {
                command.Parameters.AddWithValue("$value", value);
            }

            command.ExecuteNonQuery();
        }

        await world.StartFromStateAsync(world.StateDirectory);
        var place = world.Driver!.VerifierFor(root.Id)!.Place;

        Assert.NotNull(place.Restarted);
        Assert.Equal(0, place.Listed);
        Assert.Equal(1, place.Remaining);
        var status = await SettleAsync(world);
        Assert.Null(status.Reason);
        Assert.False(Directory.Exists(Path.Combine(world.StateDirectory, "quarantine")));
        Assert.Equal(3, (await WalkAsync(world, root)).Listed);
    }

    /// <summary>
    /// A rebinding takes the walk's place with the epoch it belonged to, quarantined with the rest of the old state, and the
    /// rebound root's walk begins afresh; a removal archives the place with the root's state and leaves no walk running.
    /// </summary>
    [Fact]
    public async Task ARebindingOrARemovalTakesThePlaceWithItsEpoch()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "f2/b.txt", Content("b", 1));
        world.Write("r2", "f1/a.txt", Content("a", 1));
        world.Write("r2", "f2/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await StepAsync(world, root, 2);

        var (_, rebindDigest) = world.Driver!.PlanRebind(root.Id, world.RootPath("r2"));
        var payload = new System.Text.Json.Nodes.JsonObject { ["path"] = world.RootPath("r2") }.ToJsonString();
        Assert.Equal(OperationState.Completed, (await world.Driver.AdmitRebindAsync(root.Id, "rebind-r", payload, "test", world.RootPath("r2"), rebindDigest, Cancel)).State);

        var rebound = world.Driver.VerifierFor(root.Id)!.Place;
        Assert.Equal(0, rebound.Listed);
        Assert.Equal(1, rebound.Remaining);
        var quarantined = Assert.Single(Directory.GetFiles(Path.Combine(world.StateDirectory, "quarantine"), VerifierPlace.FileName, SearchOption.AllDirectories));
        Assert.Equal(2L, ListedIn(quarantined));

        await SettleAsync(world);
        await StepAsync(world, root, 1);
        var (_, removeDigest) = world.Driver.PlanRemoveRoot(root.Id);
        Assert.Equal(OperationState.Completed, (await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", removeDigest, Cancel)).State);

        Assert.Null(world.Driver.VerifierFor(root.Id));
        var archive = Assert.Single(world.Registry.Retired()).Archive;
        Assert.Equal(1L, ListedIn(Path.Combine(archive, VerifierPlace.FileName)));
    }

    /// <summary>
    /// Closing the place waits for the lock every read and write of its connection holds, so a stop never closes the
    /// connection under a use on another thread: while the lock is held the closing does not finish, and it finishes once
    /// the lock is let go.
    /// </summary>
    [Fact]
    public async Task ClosingThePlaceWaitsForAUseOfItsConnectionUnderWay()
    {
        var directory = Directory.CreateTempSubdirectory("verifier-place-").FullName;
        try
        {
            var place = VerifierPlace.Open(directory, "epoch", "root", TimeProvider.System);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(
                () =>
                {
                    lock (place.Gate)
                    {
                        held.Set();
                        release.Wait(TimeSpan.FromSeconds(15), Cancel);
                    }
                },
                Cancel);
            Assert.True(held.Wait(TimeSpan.FromSeconds(15), Cancel));

            var closing = Task.Run(place.Dispose, Cancel);
            await Task.Delay(TimeSpan.FromMilliseconds(500), Cancel);
            Assert.False(closing.IsCompleted);

            release.Set();
            await closing.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
            await holder.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// The walk never steps while the root's step gate is held, as a pass holds it, and goes on once it is let go; and a
    /// pass waits for a step whose listing is in flight, ending only after the listing ends.
    /// </summary>
    [Fact]
    public async Task AStepOfAWalkNeverRunsBesideTheRootsPass()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "f2/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        var gate = world.Driver.StepGateFor(root.Id)!;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        await gate.WaitAsync(Cancel);
        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), stop.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(1500), Cancel);
        Assert.Equal(0, place.Listed);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.RemoteClient(root).ListingHold = path =>
        {
            if (path != "f1")
            {
                return null;
            }

            reached.TrySetResult();
            return release.Task;
        };
        gate.Release();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        var pass = world.PassAsync();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        Assert.False(pass.IsCompleted);
        release.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
    }

    /// <summary>
    /// A stop ends a step whose listing hangs within its bound: the service's stop ends the loop, and a root's own stop,
    /// here its removal, ends the step, so the loop goes on to walk another root.
    /// </summary>
    [Fact]
    public async Task AStopEndsAStepWhoseListingHangs()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        var other = world.Register("s");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("s", "f1/a.txt", Content("s", 1));
        await world.StartDriverAsync();
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
        }

        using var pressure = new PressureDirectory(0);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        world.RemoteClient(root).ListingHold = path =>
        {
            reached.TrySetResult();
            return never.Task;
        };

        // Where a stop fails to end the step, the hold is let go at the end, so the failing test still ends.
        try
        {
            using (var stop = new CancellationTokenSource())
            {
                var walks = world.Driver!.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), stop.Token);
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
                await stop.CancelAsync();
                await walks.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            }

            reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var running = new CancellationTokenSource();
            var walking = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), running.Token);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
            var (_, removeDigest) = world.Driver.PlanRemoveRoot(root.Id);
            var removal = world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", removeDigest, Cancel);
            Assert.Equal(OperationState.Completed, (await removal.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).State);
            await WaitUntilAsync(() => world.Driver.VerifierFor(other.Id)!.Place.FinishedAt is not null);
            Assert.False(walking.IsCompleted);

            await running.CancelAsync();
            await walking.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        }
        finally
        {
            never.TrySetResult();
        }
    }

    /// <summary>
    /// A root's stop waits for a turn of its walk under way, here a hand-over held in its reading of Proton, which no stop's
    /// token reaches: the removal stays unfinished while the turn holds the root's step gate, and once the turn ends it
    /// finishes, the turn having faulted on nothing the stop closed.
    /// </summary>
    [Fact]
    public async Task ARootsStopWaitsForATurnOfItsWalkUnderWay()
    {
        await using var world = new DriverWorld();
        var faults = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = line =>
        {
            if (line.Contains(SyncDriver.WalkTurnFailed, StringComparison.Ordinal))
            {
                faults.Enqueue(line);
            }
        };
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        await WalkAsync(world, root);
        await SettleAsync(world);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        world.Inspector(root).NameUnreadableFor = _ =>
        {
            if (reached.TrySetResult())
            {
                release.Wait(TimeSpan.FromMinutes(2), Cancel);
            }

            return false;
        };
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver!.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        var (_, removeDigest) = world.Driver.PlanRemoveRoot(root.Id);
        var removal = world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", removeDigest, Cancel);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        var removedDuringTheTurn = removal.IsCompleted;
        release.Set();

        Assert.False(removedDuringTheTurn);
        Assert.Equal(OperationState.Completed, (await removal.WaitAsync(TimeSpan.FromSeconds(15), Cancel)).State);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        Assert.Empty(faults);
    }

    /// <summary>A paused root's walk lists nothing, and goes on once the root resumes.</summary>
    [Fact]
    public async Task APausedRootWalksNothing()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        world.Driver.Admit("pause", root.Id, "pause-r", "{}", "test", expectedGeneration: null);
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), stop.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(1500), Cancel);
        Assert.Equal(0, place.Listed);

        world.Driver.Admit("resume", root.Id, "resume-r", "{}", "test", expectedGeneration: null);
        await WaitUntilAsync(() => place.FinishedAt is not null);
        Assert.Equal(2, place.Listed);

        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
    }

    /// <summary>Two roots' walks take turns, one listing of each, so the account's roots share the one budget.</summary>
    [Fact]
    public async Task TwoRootsWalksTakeTurns()
    {
        await using var world = new DriverWorld();
        var first = world.Register("r1");
        var second = world.Register("r2");
        foreach (var name in new[] { "r1", "r2" })
        {
            world.Write(name, "f1/a.txt", Content(name, 1));
            world.Write(name, "f2/b.txt", Content(name, 2));
        }

        await world.StartDriverAsync();
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
        }

        var listings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.RemoteClient(first).ListingHold = path => { listings.Enqueue("r1"); return null; };
        world.RemoteClient(second).ListingHold = path => { listings.Enqueue("r2"); return null; };
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver!.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), stop.Token);
        await WaitUntilAsync(() => world.Driver.VerifierFor(first.Id)!.Place.FinishedAt is not null && world.Driver.VerifierFor(second.Id)!.Place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.Equal(["r1", "r2", "r1", "r2", "r1", "r2"], listings.Take(6));
    }

    /// <summary>Every listing of a walk waits on the pacer: under pressure without end, each begins about a floor after the last.</summary>
    [Fact]
    public async Task EveryListingOfAWalkWaitsOnThePacer()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "f2/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var started = new System.Collections.Concurrent.ConcurrentQueue<long>();
        world.RemoteClient(root).ListingHold = path => { started.Enqueue(TimeProvider.System.GetTimestamp()); return null; };
        using var pressure = new PressureDirectory(50);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver!.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(400)), stop.Token);
        await WaitUntilAsync(() => world.Driver.VerifierFor(root.Id)!.Place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        var times = started.ToArray();
        Assert.Equal(3, times.Length);
        for (var index = 1; index < times.Length; index++)
        {
            Assert.True(TimeProvider.System.GetElapsedTime(times[index - 1], times[index]) >= TimeSpan.FromMilliseconds(350));
        }
    }

    /// <summary>
    /// A walk begins again a day after the last began, or as the last finished when it took longer than a day; one fact
    /// rather than a theory, so a change that breaks either half fails it whole.
    /// </summary>
    [Fact]
    public void AWalkBeginsAgainADayAfterItBeganOrAsItFinishesWhenItTookLonger()
    {
        var began = new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(began + TimeSpan.FromHours(24), WalkTiming.Default.NextWalk(began, began + TimeSpan.FromHours(2)));
        Assert.Equal(began + TimeSpan.FromHours(24), WalkTiming.Default.NextWalk(began, began + TimeSpan.FromHours(24)));
        Assert.Equal(began + TimeSpan.FromHours(30), WalkTiming.Default.NextWalk(began, began + TimeSpan.FromHours(30)));
    }

    /// <summary>A walk's back-off doubles from a minute up to thirty, and stays there while the condition lasts.</summary>
    [Fact]
    public void AWalksBackOffDoublesFromAMinuteUpToThirty()
    {
        var minutes = new List<double>();
        TimeSpan? last = null;
        for (var wait = 0; wait < 7; wait++)
        {
            last = WalkTiming.Default.NextBackoff(last);
            minutes.Add(last.Value.TotalMinutes);
        }

        Assert.Equal([1, 2, 4, 8, 16, 30, 30], minutes);
    }

    /// <summary>
    /// A rate limit holds every root's walk until its wait ends, and doubles while it comes back; any other wait holds only
    /// its own root's walk; and a step that moves a root's walk ends its wait and the account's, so the next begins again
    /// from the first.
    /// </summary>
    [Fact]
    public void ARateLimitHoldsEveryWalkAndAStepThatMovesEndsTheWaits()
    {
        var clock = new SteppingClock();
        var waits = new WalkWaits(WalkTiming.Default, clock);

        waits.RateLimited();
        clock.Pass(TimeSpan.FromSeconds(59));
        Assert.True(waits.Holds(1));
        Assert.True(waits.Holds(2));
        clock.Pass(TimeSpan.FromSeconds(1));
        Assert.False(waits.Holds(2));
        waits.RateLimited();
        clock.Pass(TimeSpan.FromSeconds(119));
        Assert.True(waits.Holds(2));
        waits.Moved(1);
        Assert.False(waits.Holds(2));

        waits.Waited(1);
        clock.Pass(TimeSpan.FromMinutes(1));
        waits.Waited(1);
        clock.Pass(TimeSpan.FromSeconds(119));
        Assert.True(waits.Holds(1));
        Assert.False(waits.Holds(2));
        waits.Moved(1);
        Assert.False(waits.Holds(1));
        waits.Waited(1);
        clock.Pass(TimeSpan.FromMinutes(1));
        Assert.False(waits.Holds(1));
    }

    /// <summary>
    /// A wait is measured on the time provider's timestamps: the wall clock stepping back a day neither lengthens it nor
    /// keeps it past its minute, and stepping forward a day does not end it early.
    /// </summary>
    [Fact]
    public void AWaitIsNeverMovedByAStepOfTheWallClock()
    {
        var clock = new SteppingClock();
        var waits = new WalkWaits(WalkTiming.Default, clock);

        waits.Waited(1);
        clock.Step(TimeSpan.FromDays(1));
        Assert.True(waits.Holds(1));
        clock.Pass(TimeSpan.FromMinutes(1));
        Assert.False(waits.Holds(1));

        waits.Waited(1);
        clock.Step(-TimeSpan.FromDays(1));
        clock.Pass(TimeSpan.FromMinutes(2));
        Assert.False(waits.Holds(1));
    }

    /// <summary>A time provider whose timestamps advance only when time is passed and whose wall clock can also be stepped apart from them.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        private DateTimeOffset _wall = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => _wall;

        /// <summary>Lets time pass: the timestamps and the wall clock move on together.</summary>
        public void Pass(TimeSpan span)
        {
            _ticks += span.Ticks;
            _wall += span;
        }

        /// <summary>Steps the wall clock alone, as a correction of the system's clock does.</summary>
        public void Step(TimeSpan span) => _wall += span;
    }

    /// <summary>
    /// A finished walk is not begun again before it is due, and once due it begins again at the root with its counts
    /// afresh, keeping a candidate still waiting for its second reading, here one the new walk no longer finds.
    /// </summary>
    [Fact]
    public async Task AFinishedWalkBeginsAgainOnlyOnceDueKeepingTheCandidatesStillWaiting()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var added = tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1), interval: TimeSpan.FromSeconds(4)), stop.Token);
        await WaitUntilAsync(() => place.FinishedAt is not null);
        var began = place.BeganAt;
        tree.Remove(added);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        Assert.Equal(began, place.BeganAt);

        await WaitUntilAsync(() => place.BeganAt > began && place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.Equal(added.Id, Assert.Single(place.Candidates()).Id);
        Assert.Equal(2, place.Listed);
    }

    /// <summary>
    /// A rate limit on one root's listing holds every root's walk through its back-off, since Proton limits the account,
    /// and once the limit lifts both walks go on and finish.
    /// </summary>
    [Fact]
    public async Task ARateLimitHoldsEveryRootsWalkThroughItsBackOff()
    {
        await using var world = new DriverWorld();
        var first = world.Register("r1");
        var second = world.Register("r2");
        world.Write("r1", "f1/a.txt", Content("a", 1));
        world.Write("r2", "f1/a.txt", Content("b", 1));
        await world.StartDriverAsync();
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
        }

        var limited = true;
        world.RemoteClient(first).FailListingPartway = (path, returned) => Volatile.Read(ref limited) && returned == 0 ? FileSystemErrorCode.RateLimited : null;
        var firstPlace = world.Driver!.VerifierFor(first.Id)!.Place;
        var secondPlace = world.Driver.VerifierFor(second.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(3)), stop.Token);
        await WaitUntilAsync(() => firstPlace.Reasons().ContainsKey(VerifierGapReason.RateLimited));
        await Task.Delay(TimeSpan.FromSeconds(1.5), Cancel);
        Assert.Equal(0, secondPlace.Listed);
        Assert.Equal(1, firstPlace.Reasons()[VerifierGapReason.RateLimited]);

        Volatile.Write(ref limited, false);
        await WaitUntilAsync(() => firstPlace.FinishedAt is not null && secondPlace.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
    }

    /// <summary>
    /// A walk whose session has ended waits out its back-off rather than trying again at once, and once the session
    /// returns it goes on from its place, neither begun again nor listing a folder twice.
    /// </summary>
    [Fact]
    public async Task ASignOutHoldsTheWalkAndItsReturnResumesFromThePlace()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "f2/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await StepAsync(world, root, 1);
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        var began = place.BeganAt;
        world.Session.Ended = "signed out";
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(3)), stop.Token);
        await WaitUntilAsync(() => place.Reasons().ContainsKey(VerifierGapReason.SessionEnded));
        await Task.Delay(TimeSpan.FromSeconds(1.5), Cancel);
        Assert.Equal(1, place.Reasons()[VerifierGapReason.SessionEnded]);
        Assert.Equal(1, place.Listed);

        world.Session.Ended = null;
        await WaitUntilAsync(() => place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.Equal(3, place.Listed);
        Assert.Equal(began, place.BeganAt);
    }

    /// <summary>
    /// Once a pass of the root has ended after a difference was found, the loop's next turn of the root hands it over, once
    /// for that pass, and the next pass brings it into the local tree.
    /// </summary>
    [Fact]
    public async Task TheLoopHandsADifferenceOverOnceAPassOfTheRootHasEnded()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
        await WaitUntilAsync(() => place.FinishedAt is not null);
        Assert.Single(place.Candidates());
        Assert.Equal(0, place.HandedOver);

        await world.PassAsync();
        await WaitUntilAsync(() => place.HandedOver == 1);
        await SettleAsync(world);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.True(world.LocalSnapshot("r").ContainsKey("new.txt"));
        Assert.Equal(1, world.Events(root).HandOverBatches);
    }

    /// <summary>
    /// A turn that faults, here a hand-over the source refuses, is logged and holds the root's walk through its back-off
    /// rather than being tried again at once, and the hand-over is made once the back-off ends.
    /// </summary>
    [Fact]
    public async Task ATurnThatFaultsHoldsTheRootsWalkThroughItsBackOff()
    {
        await using var world = new DriverWorld();
        var faults = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = line =>
        {
            if (line.Contains(SyncDriver.WalkTurnFailed, StringComparison.Ordinal))
            {
                faults.Enqueue(line);
            }
        };
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        var place = world.Driver!.VerifierFor(root.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(3)), stop.Token);
        await WaitUntilAsync(() => place.FinishedAt is not null);
        world.Events(root).RefusesHandOver = true;
        await world.PassAsync();
        await WaitUntilAsync(() => !faults.IsEmpty);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Cancel);
        Assert.Single(faults);

        world.Events(root).RefusesHandOver = false;
        await WaitUntilAsync(() => place.HandedOver == 1);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
    }

    /// <summary>
    /// A root's status follows its walk: the folders listed and still to list as it goes, then its finish as the last one,
    /// a folder whose tries ran out as a standing gap with its reason counted, the difference found waiting, once handed
    /// over counted as handed over and still waiting, and once a pass has brought it to the engine no longer waiting.
    /// </summary>
    [Fact]
    public async Task TheWalksProgressAndFindingsShowInTheRootsStatus()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        world.Write("r", "bad/b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        world.RemoteClient(root).FailListingPartway = (path, _) => path == "bad" ? FileSystemErrorCode.IntegrityFailure : null;

        var begun = VerifierStatusOf(world);
        Assert.Equal(((DateTimeOffset?)null, 0L, 1L, 0L), (begun.FinishedAt, begun.FoldersListed, begun.FoldersRemaining, begun.Candidates));
        Assert.NotNull(begun.BeganAt);
        Assert.Null(begun.Problem);
        await StepAsync(world, root, 1);
        var listed = VerifierStatusOf(world);
        Assert.Equal((1L, 2L, 1L), (listed.FoldersListed, listed.FoldersRemaining, listed.Candidates));

        var place = await WalkAsync(world, root);
        var finished = VerifierStatusOf(world);
        Assert.Equal(place.FinishedAt, finished.FinishedAt);
        Assert.Equal(finished.FinishedAt, finished.LastFinishedAt);
        Assert.Equal((2L, 0L, 1L, 1L), (finished.FoldersListed, finished.FoldersRemaining, finished.StandingGaps, finished.Candidates));
        Assert.Equal([new VerifierReasonCount(VerifierGapReason.Unfaithful, 3)], finished.Reasons!);

        await SettleAsync(world);
        await world.Driver!.HandOverAsync(root.Id, Cancel);
        var handed = VerifierStatusOf(world);
        Assert.Equal((1L, 1L), (handed.Candidates, handed.HandedOver));

        await SettleAsync(world);
        await world.Driver.HandOverAsync(root.Id, Cancel);
        var confirmed = VerifierStatusOf(world);
        Assert.Equal((0L, 1L), (confirmed.Candidates, confirmed.HandedOver));
    }

    /// <summary>A walk begun again clears its finish and its counts, and status keeps the last walk's finish until the next one ends.</summary>
    [Fact]
    public async Task TheLastWalksFinishIsKeptThroughAWalkBegunAgain()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var finished = (await WalkAsync(world, root)).FinishedAt!.Value;

        world.Driver!.VerifierFor(root.Id)!.BeginAgain();
        var again = VerifierStatusOf(world);
        Assert.Null(again.FinishedAt);
        Assert.Equal(finished, again.LastFinishedAt);
        Assert.Equal((0L, 1L), (again.FoldersListed, again.FoldersRemaining));

        var place = await WalkAsync(world, root);
        Assert.Equal(place.FinishedAt, VerifierStatusOf(world).LastFinishedAt);
    }

    /// <summary>
    /// A place that cannot be opened leaves the root running without a verifier, and status gives the reason it has none,
    /// here a directory standing where the store would be.
    /// </summary>
    [Fact]
    public async Task APlaceThatCannotBeOpenedLeavesTheRootRunningWithTheReasonInStatus()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "f1/a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await world.StopDriverAsync();
        var store = Path.Combine(world.StateDirectory, "roots", root.Id.ToString(CultureInfo.InvariantCulture), VerifierPlace.FileName);
        foreach (var file in new[] { store, store + "-wal", store + "-shm" })
        {
            File.Delete(file);
        }

        Directory.CreateDirectory(store);
        await world.StartFromStateAsync(world.StateDirectory);

        Assert.Null(world.Driver!.VerifierFor(root.Id));
        await SettleAsync(world);
        var verifier = VerifierStatusOf(world);
        Assert.StartsWith("Couldn't open the saved background-check progress: ", verifier.Problem, StringComparison.Ordinal);
        Assert.Null(verifier.BeganAt);
    }

    /// <summary>A closed place gives no state, so status read as a root stops finds no verifier rather than a closed connection.</summary>
    [Fact]
    public void AClosedPlaceGivesNoState()
    {
        var directory = Directory.CreateTempSubdirectory("verifier-place-").FullName;
        try
        {
            var place = VerifierPlace.Open(directory, "epoch", "root", TimeProvider.System);
            Assert.Equal(1L, place.State()!.Remaining);

            place.Dispose();

            Assert.Null(place.State());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A request that joins a whole read leaves the root's walk due, and once the read has ended the loop begins a fresh
    /// walk at the root, here of a walk finished with its cadence a day away, and the walk is no longer due.
    /// </summary>
    [Fact]
    public async Task AWalkAJoinedReadLeftDueBeginsOnceTheReadHasEnded()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/one.txt", Content("one", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var place = await WalkAsync(world, root);
        var began = place.BeganAt;

        world.Driver!.Admit("reconcile", root.Id, "reconcile-joined", "{}", "test", expectedGeneration: null);
        var joined = false;
        world.CrashWhen = point =>
        {
            if (!joined && point.StartsWith("remote:enumerate:before:", StringComparison.Ordinal) && Assert.Single(world.Driver!.LatestStatuses()).WholeRead is not null)
            {
                joined = true;
                world.Events(root).RequestWholeRead(WholeReadCause.CommitNotHeld);
            }

            return false;
        };
        await SettleAsync(world);
        Assert.True(joined);
        Assert.True(Assert.Single(world.Driver.LatestStatuses()).VerifierWalkDue);
        Assert.Equal(began, place.BeganAt);
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
        await WaitUntilAsync(() => place.BeganAt > began && place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.False(Assert.Single(world.Driver.LatestStatuses()).VerifierWalkDue);
    }

    /// <summary>
    /// A walk's finish makes the root's suppression sweep due: a suppression whose object was emptied from Trash stays
    /// through a settled pass with no sweep due, though no update about the object ever arrives to end it, and retires at
    /// the first settled pass after a walk finishes, while one whose object is still in Trash stays. Neither file comes back.
    /// </summary>
    [Fact]
    public async Task AFinishedWalkMakesTheSuppressionSweepDue()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        foreach (var name in new[] { "purged.txt", "trashed.txt", "kept.txt" })
        {
            world.Write("r", name, Content(name, 1));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var purged = tree.FindPath(tree.Root, "purged.txt")!;
        var trashed = tree.FindPath(tree.Root, "trashed.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "purged.txt"));
        File.Delete(Path.Combine(world.RootPath("r"), "trashed.txt"));
        await SettleAsync(world);
        var epoch = world.Registry.Roots().Single().Epoch;
        Assert.Equal(2, world.Driver!.Journal.Suppressions.ActiveAmong(root.Id, epoch, [purged.Id, trashed.Id]).Count);
        tree.Purge(purged);
        await SettleAsync(world);
        Assert.Equal(2, world.Driver.Journal.Suppressions.ActiveAmong(root.Id, epoch, [purged.Id, trashed.Id]).Count);

        var place = world.Driver.VerifierFor(root.Id)!.Place;
        using var pressure = new PressureDirectory(0);
        using (var stop = new CancellationTokenSource())
        {
            var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
            await WaitUntilAsync(() => place.FinishedAt is not null);
            await stop.CancelAsync();
            await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        }

        await SettleAsync(world);
        Assert.Equal(trashed.Id, Assert.Single(world.Driver.Journal.Suppressions.ActiveAmong(root.Id, epoch, [purged.Id, trashed.Id])));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "purged.txt")));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "trashed.txt")));
    }

    /// <summary>
    /// A place corrupt in a way its open-time checks pass, here a row counting a reason no build knows, shows as the
    /// root's verifier problem, and status still answers for the root.
    /// </summary>
    [Fact]
    public async Task APlaceRowNamingNoReasonShowsAsTheVerifiersProblemAndStatusStillAnswers()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var store = Path.Combine(world.StateDirectory, "roots", root.Id.ToString(CultureInfo.InvariantCulture), VerifierPlace.FileName);
        using (var connection = new SqliteConnection(SqliteConnections.For(store)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO reasons (reason, count) VALUES ('NoSuchReason', 1)";
            command.ExecuteNonQuery();
        }

        var status = Assert.Single(world.Driver!.LatestStatuses());

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.StartsWith("Couldn't read the saved background-check progress: ", status.Verifier!.Problem, StringComparison.Ordinal);
    }

    /// <summary>
    /// The walk a joined read leaves due is kept in the place, so after a restart, whose source has lost the join from
    /// memory as a real source does, status still shows it due, the loop leaves it while a read is under way, as a read
    /// asked for before the stop is delivered again, and begins the fresh walk once that read ends, which clears it.
    /// </summary>
    [Fact]
    public async Task AWalkAJoinedReadLeftDueSurvivesARestartAndBeginsOnceNoReadIsUnderWay()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/one.txt", Content("one", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var began = (await WalkAsync(world, root)).BeganAt;
        world.Driver!.Admit("reconcile", root.Id, "reconcile-joined", "{}", "test", expectedGeneration: null);
        var joined = false;
        world.CrashWhen = point =>
        {
            if (!joined && point.StartsWith("remote:enumerate:before:", StringComparison.Ordinal) && Assert.Single(world.Driver!.LatestStatuses()).WholeRead is not null)
            {
                joined = true;
                world.Events(root).RequestWholeRead(WholeReadCause.CommitNotHeld);
            }

            return false;
        };
        await SettleAsync(world);
        Assert.True(joined);
        world.CrashWhen = null;

        await world.StopDriverAsync();
        world.Events(root).LoseMemory();
        await world.StartFromStateAsync(world.StateDirectory);
        await SettleAsync(world);
        Assert.False(world.Events(root).WholeReads.WalkDue);
        Assert.True(Assert.Single(world.Driver!.LatestStatuses()).VerifierWalkDue);
        var place = world.Driver.VerifierFor(root.Id)!.Place;
        Assert.Equal(began, place.BeganAt);
        world.Events(root).WholeReads.Delivered(DateTimeOffset.UtcNow);
        using var pressure = new PressureDirectory(0);
        using var stop = new CancellationTokenSource();

        var walks = world.Driver.RunWalksAsync(pressure.Pacer(TimeSpan.FromMilliseconds(100)), Quick(TimeSpan.FromSeconds(1)), stop.Token);
        await Task.Delay(TimeSpan.FromSeconds(2), Cancel);
        Assert.Equal(began, place.BeganAt);
        world.Events(root).WholeReads.Ended();
        await WaitUntilAsync(() => place.BeganAt > began && place.FinishedAt is not null);
        await stop.CancelAsync();
        await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.False(Assert.Single(world.Driver.LatestStatuses()).VerifierWalkDue);
    }

    /// <summary>
    /// A difference handed over stays in the place until a reading after a later pass finds both sides agreeing, so one
    /// whose delivery a stop lost, as a real source's memory is lost, is handed over again after the restart and reaches
    /// the root, and the reading after that drops it without another hand-over.
    /// </summary>
    [Fact]
    public async Task ADifferenceWhoseHandOverAStopLostIsHandedOverAgainAfterTheRestart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "new.txt", Content("new", 1));
        await WalkAsync(world, root);
        await SettleAsync(world);
        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), await world.Driver!.HandOverAsync(root.Id, Cancel));
        Assert.Equal(1, world.Events(root).AwaitingHandOver);

        await world.StopDriverAsync();
        world.Events(root).LoseMemory();
        await world.StartFromStateAsync(world.StateDirectory);
        await SettleAsync(world);
        Assert.False(world.LocalSnapshot("r").ContainsKey("new.txt"));
        Assert.Equal(new VerifierReadAgain(0, 0, 1, 0), await world.Driver!.HandOverAsync(root.Id, Cancel));
        await SettleAsync(world);
        Assert.True(world.LocalSnapshot("r").ContainsKey("new.txt"));

        Assert.Equal(new VerifierReadAgain(1, 0, 0, 0), await world.Driver.HandOverAsync(root.Id, Cancel));
        var place = world.Driver.VerifierFor(root.Id)!.Place;
        Assert.Empty(place.Candidates());
        Assert.Equal(2, place.HandedOver);
        Assert.Equal(1, world.Events(root).HandOverBatches);
    }

    /// <summary>The folders a walk is measured against are counted again at each local verification, so status never reads a count days old.</summary>
    [Fact]
    public async Task TheFoldersKnownAreCountedAgainAtEachLocalVerification()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/f.txt", Content("a", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        await WalkAsync(world, root);
        var before = VerifierStatusOf(world).FoldersKnown;

        // The count reads the engine's remote store, so the new folder has to have reached it before anything counts.
        world.Write("r", "b/g.txt", Content("b", 1));
        await SettleAsync(world);
        Assert.Equal(before, VerifierStatusOf(world).FoldersKnown);

        world.Driver!.RequestLocalVerification();
        await world.PassAsync();

        var after = VerifierStatusOf(world).FoldersKnown;
        Assert.True(after > before, $"{before} folders before the verification, {after} after it");
    }

    /// <summary>The single root's verifier as its status gives it.</summary>
    private static VerifierStatus VerifierStatusOf(DriverWorld world) => Assert.Single(world.Driver!.LatestStatuses()).Verifier!;

    /// <summary>The loop's timing in these tests: looks every tenth of a second, a back-off of one length, and a walk a day unless given.</summary>
    private static WalkTiming Quick(TimeSpan backoff, TimeSpan? interval = null) =>
        new(Idle: TimeSpan.FromMilliseconds(100), Busy: TimeSpan.FromMilliseconds(100), FirstBackoff: backoff, LongestBackoff: backoff, Interval: interval ?? TimeSpan.FromDays(1));

    /// <summary>Waits up to thirty seconds for a condition, failing the test when it never holds.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < 300 && !condition(); waited++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancel);
        }

        Assert.True(condition());
    }

    /// <summary>A directory of pressure readings standing in for /proc/pressure, every reading at one share.</summary>
    private sealed class PressureDirectory : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("verifier-pressure-").FullName;

        public PressureDirectory(double share)
        {
            foreach (var name in new[] { "cpu", "io", "memory" })
            {
                File.WriteAllText(Path.Combine(_path, name), string.Create(CultureInfo.InvariantCulture, $"some avg10={share:F2} avg60=0.00 avg300=0.00 total=0\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n"));
            }
        }

        /// <summary>A pacer over these readings at the listings' thresholds, holding work at most <paramref name="floor"/>.</summary>
        public PressurePacer Pacer(TimeSpan floor) =>
            new(new PressurePacerOptions(10, 10, 1, floor, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), _path));

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    /// <summary>Settles the driver's roots, failing the test unless the single root reads up to date within six passes.</summary>
    private static async Task<RootStatus> SettleAsync(DriverWorld world)
    {
        RootStatus? status = null;
        for (var pass = 0; pass < 6 && status?.State != RootState.UpToDate; pass++)
        {
            status = Assert.Single(await world.PassAsync());
        }

        Assert.Equal(RootState.UpToDate, status!.State);
        return status;
    }

    /// <summary>Admits a change of the root's exclusion rules as the control socket would.</summary>
    private static Task<OperationRecord> SetExclusionsAsync(DriverWorld world, RegisteredRoot root, string[] rules)
    {
        var payload = new System.Text.Json.Nodes.JsonObject { ["root_id"] = root.Id, ["rules"] = new System.Text.Json.Nodes.JsonArray([.. rules.Select(rule => (System.Text.Json.Nodes.JsonNode)rule)]) }.ToJsonString();
        return world.Driver!.AdmitSetExclusionsAsync(root.Id, rules, $"set-{Guid.NewGuid():N}", payload, "test", expectedGeneration: null, Cancel);
    }

    /// <summary>Admits a reconcile, which reads Proton whole, and runs passes until it completes.</summary>
    private static async Task ReconcileAsync(DriverWorld world, RegisteredRoot root)
    {
        var reconcile = world.Driver!.Admit("reconcile", root.Id, $"reconcile-{Guid.NewGuid():N}", "{}", "test", expectedGeneration: null);
        for (var pass = 0; pass < 3 && world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State != OperationState.Completed; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(OperationState.Completed, world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State);
    }

    /// <summary>Steps the root's walk until it finishes, recording each step, and returns its place.</summary>
    private static async Task<VerifierPlace> WalkAsync(DriverWorld world, RegisteredRoot root, List<VerifierStepResult>? steps = null)
    {
        var verifier = world.Driver!.VerifierFor(root.Id) ?? throw new InvalidOperationException("The root has no verifier");
        for (var step = 0; step < StepBound; step++)
        {
            var result = await verifier.StepAsync(Cancel);
            steps?.Add(result);
            if (result.Step == VerifierStep.Finished)
            {
                return verifier.Place;
            }
        }

        throw new InvalidOperationException($"The walk did not finish within {StepBound} steps");
    }

    /// <summary>Steps the root's walk a number of times, each step required to list a folder.</summary>
    private static async Task StepAsync(DriverWorld world, RegisteredRoot root, int count)
    {
        var verifier = world.Driver!.VerifierFor(root.Id)!;
        for (var step = 0; step < count; step++)
        {
            Assert.Equal(VerifierStep.Listed, (await verifier.StepAsync(Cancel)).Step);
        }
    }

    /// <summary>The folders a place's walk had listed, read from its store on disk.</summary>
    private static long ListedIn(string store)
    {
        using var connection = new SqliteConnection(SqliteConnections.For(store, SqliteOpenMode.ReadOnly));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT listed FROM walk";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
