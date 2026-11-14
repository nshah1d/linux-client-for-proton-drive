using System.Text.RegularExpressions;
using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Every whole read of a root's remote folder is asked for with its cause, named in status while it runs with how far it
/// has gone, and joined by a request made meanwhile, which leaves a verifier walk due rather than a second read.
/// </summary>
public sealed class WholeReadStatusTests
{
    /// <summary>The whole-read requests the source makes, by file and cause; any other is a route this list has not seen.</summary>
    private static readonly string[] Requests =
    [
        "SyncDriver.Exclusions.cs: ExclusionRulesChanged",
        "SyncDriver.cs: CommitNotHeld",
        "SyncDriver.cs: CreatesReleased",
        "SyncDriver.cs: NamingChanged",
        "SyncDriver.cs: Reconcile",
        "SyncDriver.cs: RemoteUnreachable",
    ];

    /// <summary>The driver hands its listing gate to every root's client, so the engine's listings of a whole read pass it.</summary>
    [Fact]
    public async Task EveryListingOfARootPassesTheDriversGate()
    {
        var quiet = Path.Combine(Path.GetTempPath(), $"pdl-psi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(quiet);
        foreach (var name in new[] { "cpu", "io", "memory" })
        {
            File.WriteAllText(Path.Combine(quiet, name), "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
        }

        try
        {
            await using var world = new DriverWorld();
            world.ListingGate = new ListingGate(new PressurePacer(new PressurePacerOptions(10, 10, 1, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(250), quiet)), every: 1);
            world.Register("r");
            world.Write("r", "a/one.txt", Content("one", 1));
            world.Write("r", "b/two.txt", Content("two", 1));
            await world.StartDriverAsync();
            Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
            Assert.True(world.ListingGate.Listings >= 3, $"{world.ListingGate.Listings} listings passed the gate");
        }
        finally
        {
            Directory.Delete(quiet, recursive: true);
        }
    }

    [Fact]
    public async Task AWholeReadUnderWayIsNamedInStatusWithItsCauseAndProgress()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/one.txt", Content("one", 1));
        world.Write("r", "b/two.txt", Content("two", 1));
        world.Write("r", "c/three.txt", Content("three", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).WholeRead);

        RootStatus? during = null;
        var listings = 0;
        world.CrashWhen = point =>
        {
            if (point.StartsWith("remote:enumerate:before:", StringComparison.Ordinal) && ++listings == 3)
            {
                during = Assert.Single(world.Driver!.LatestStatuses());
            }

            return false;
        };
        world.Driver!.Admit("reconcile", root.Id, "reconcile-reads-whole", "{}", "test", expectedGeneration: null);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        var read = during?.WholeRead;
        Assert.NotNull(read);
        Assert.Equal([WholeReadCause.Reconcile], read.Causes);
        Assert.InRange(read.BeganAt, during!.PassingSince!.Value, DateTimeOffset.UtcNow);
        Assert.True(read.FoldersListed >= 2, $"{read.FoldersListed} listings counted at the third");
        Assert.True(read.FoldersKnown >= 4, $"{read.FoldersKnown} folders counted for a root holding three");
        Assert.NotNull(read.ExpectedEnd);
        Assert.False(during.VerifierWalkDue);

        var after = Assert.Single(world.Driver!.LatestStatuses());
        Assert.Null(after.WholeRead);
        Assert.False(after.VerifierWalkDue);
    }

    /// <summary>
    /// A request made while a reconcile's whole read runs, here the one a commit Proton does not hold makes, joins that read:
    /// one read is delivered, it carries both causes, and a verifier walk is left due for the folders the read listed
    /// before the request.
    /// </summary>
    [Fact]
    public async Task ARequestDuringAWholeReadJoinsItAndLeavesAWalkDue()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a/one.txt", Content("one", 1));
        world.Write("r", "b/two.txt", Content("two", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var delivered = world.Events(root).WholeReadsDelivered;

        world.Driver!.Admit("reconcile", root.Id, "reconcile-joined", "{}", "test", expectedGeneration: null);
        RootStatus? during = null;
        world.CrashWhen = point =>
        {
            if (during is null && point.StartsWith("remote:enumerate:before:", StringComparison.Ordinal)
                && Assert.Single(world.Driver!.LatestStatuses()).WholeRead is not null)
            {
                world.Events(root).RequestWholeRead(WholeReadCause.CommitNotHeld);
                during = Assert.Single(world.Driver!.LatestStatuses());
            }

            return false;
        };
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal([WholeReadCause.Reconcile, WholeReadCause.CommitNotHeld], during?.WholeRead?.Causes);
        Assert.True(during!.VerifierWalkDue);
        Assert.Equal(delivered + 1, world.Events(root).WholeReadsDelivered);
        var after = Assert.Single(world.Driver!.LatestStatuses());
        Assert.Null(after.WholeRead);
        Assert.True(after.VerifierWalkDue);
    }

    /// <summary>The walk a joined request leaves due is given up once, and only once the read it joined has ended.</summary>
    [Fact]
    public void AJoinedReadsWalkIsTakenOnceAndOnlyAfterTheReadEnds()
    {
        var reads = new WholeReads();
        Assert.False(reads.TakeWalkDue());
        Assert.True(reads.Request(WholeReadCause.Reconcile));
        reads.Delivered(DateTimeOffset.UnixEpoch);
        Assert.False(reads.Request(WholeReadCause.CommitNotHeld));

        Assert.False(reads.TakeWalkDue());
        reads.Ended();
        Assert.True(reads.TakeWalkDue());
        Assert.False(reads.TakeWalkDue());
        Assert.False(reads.WalkDue);
    }

    /// <summary>
    /// A durable mark naming a cause this build does not know still asks for a read, under the causes it does know or, with
    /// none, as not recorded, so a read another build left pending is never dropped.
    /// </summary>
    [Fact]
    public void AMarkNamingACauseThisBuildDoesNotKnowStillAsksForARead()
    {
        var unknown = new WholeReads();
        Assert.True(unknown.Restore($"{WholeReads.PendingMark}:ACauseThisBuildLacks"));
        Assert.Equal([WholeReadCause.NotRecorded], unknown.Pending);

        var mixed = new WholeReads();
        Assert.True(mixed.Restore($"{WholeReads.PendingMark}:ACauseThisBuildLacks,Reconcile"));
        Assert.Equal([WholeReadCause.Reconcile], mixed.Pending);
    }

    /// <summary>
    /// Every request for a whole read in the client's source names its cause, and each is on <see cref="Requests"/>, so a
    /// route added later cannot read Proton whole unseen; the event source's own reads, the only other way a whole read
    /// reaches the engine, are the three it records with their causes as it delivers them.
    /// </summary>
    [Fact]
    public void EveryRequestForAWholeReadNamesItsCauseFromItsList()
    {
        var src = SourceTree();
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" || part.EndsWith(".Tests", StringComparison.Ordinal) || part == "DriveLinux.Testing"))
            .ToList();

        var requests = files
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), @"\.RequestWholeRead\(([^)]*)\)").Select(match => (File: Path.GetFileName(path), Argument: match.Groups[1].Value)))
            .Select(call => call.Argument.StartsWith("WholeReadCause.", StringComparison.Ordinal) ? $"{call.File}: {call.Argument["WholeReadCause.".Length..]}" : $"{call.File}: no cause, {call.Argument}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(Requests, requests);

        var events = File.ReadAllText(Path.Combine(src, "DriveLinux.Service", "Remote", "RemoteEventLog.cs"));
        Assert.Equal(3, Regex.Count(events, @"new EventLogEntry<string>\(EventLogChangeType\.Skipped\)"));
        Assert.Equal(
            ["WholeReadCause.ContinuityLost", "WholeReadCause.UnreadableName", "cause"],
            Regex.Matches(events, @"WholeReads\.Delivered\(DateTimeOffset\.UtcNow, ([^)]*)\)").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["WholeReadCause.NoCursor", "cause: null"],
            Regex.Matches(events, @"StartAsync\(_storeOnScheduler!, ([^,]*),").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal));
    }

    /// <summary>The client's source tree, found as the nearest folder above the test's output that holds the solution.</summary>
    private static string SourceTree()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DriveLinux.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No folder above {AppContext.BaseDirectory} holds DriveLinux.slnx");
    }
}
