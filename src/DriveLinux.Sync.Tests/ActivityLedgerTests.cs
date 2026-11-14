using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using Proton.Drive.Shared.IO;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>The engine's activity as the ledger keeps it: items under way, and a bounded list of those finished, newest first.</summary>
public sealed class ActivityLedgerTests
{
    /// <summary>An item under way is listed with its progress, and moves to the finished list when it ends.</summary>
    [Fact]
    public void AnItemMovesFromUnderWayToFinished()
    {
        var ledger = new ActivityLedger();

        ledger.Record(Item(1, "docs", "a.txt", SyncActivityItemStatus.InProgress, new Progress(1, 4)));
        var underWay = Assert.Single(ledger.InProgress);
        Assert.Equal(("docs/a.txt", "Upload", "InProgress", 0.25), (underWay.Path, underWay.Kind, underWay.Status, underWay.Progress));
        Assert.Empty(ledger.Recent);

        ledger.Record(Item(1, "docs", "a.txt", SyncActivityItemStatus.Succeeded, Progress.Completed));
        Assert.Empty(ledger.InProgress);
        Assert.Equal(("docs/a.txt", "Succeeded"), (Assert.Single(ledger.Recent).Path, ledger.Recent[0].Status));
    }

    /// <summary>The finished list keeps the newest items only, newest first.</summary>
    [Fact]
    public void TheFinishedListIsBoundedNewestFirst()
    {
        var ledger = new ActivityLedger();

        for (var id = 0; id < ActivityLedger.RecentLimit + 5; id++)
        {
            ledger.Record(Item(id, string.Empty, $"f{id}.txt", SyncActivityItemStatus.Succeeded, Progress.Completed));
        }

        Assert.Equal(ActivityLedger.RecentLimit, ledger.Recent.Count);
        Assert.Equal($"f{ActivityLedger.RecentLimit + 4}.txt", ledger.Recent[0].Path);
        Assert.Equal("f5.txt", ledger.Recent[^1].Path);
    }

    /// <summary>
    /// The engine reports an item it passes over, such as a file written too recently to upload, as skipped at every pass,
    /// an item it abandons as cancelled, and some with no name at all; none of them is finished work, so none reaches the
    /// finished list or pushes a finished item out of it.
    /// </summary>
    [Fact]
    public void SkippedCancelledAndNamelessItemsAreNeverListedAsFinished()
    {
        var ledger = new ActivityLedger();
        ledger.Record(Item(1, "docs", "kept.txt", SyncActivityItemStatus.Succeeded, Progress.Completed));

        for (var id = 2; id < ActivityLedger.RecentLimit + 10; id++)
        {
            ledger.Record(Item(id, "docs", $"recent{id}.txt", SyncActivityItemStatus.Skipped, Progress.Completed));
            ledger.Record(Item(id, "docs", $"recent{id}.txt", SyncActivityItemStatus.Cancelled, Progress.Completed));
            ledger.Record(Item(id + 1000, string.Empty, string.Empty, SyncActivityItemStatus.Succeeded, Progress.Completed));
            ledger.Record(Item(id + 2000, string.Empty, string.Empty, SyncActivityItemStatus.InProgress, new Progress(0, 1)));
        }

        Assert.Equal("docs/kept.txt", Assert.Single(ledger.Recent).Path);
        Assert.Empty(ledger.InProgress);
    }

    /// <summary>An item under way that the engine no longer holds is dropped, as its failure would be.</summary>
    [Fact]
    public void AnItemTheEngineNoLongerHoldsLeavesTheList()
    {
        var ledger = new ActivityLedger();
        ledger.Record(Item(7, string.Empty, "gone.txt", SyncActivityItemStatus.InProgress, new Progress(0, 1)));

        ledger.ForgetUnheld(_ => false);

        Assert.Empty(ledger.InProgress);
    }

    private static SyncActivityItem<long> Item(long id, string folder, string name, SyncActivityItemStatus status, Progress progress) => new()
    {
        Id = id,
        Replica = Replica.Local,
        ActivityType = SyncActivityType.Upload,
        Status = status,
        Name = name,
        RelativeParentFolderPath = folder,
        Size = 4,
        Progress = progress,
    };
}
