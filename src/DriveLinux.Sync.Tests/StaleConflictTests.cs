using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>A conflict stays open while its kept copy is where it was kept, and is settled once that copy is gone.</summary>
public sealed class StaleConflictTests
{
    /// <summary>
    /// A name-clash copy deleted in the folder and a recovery entry no longer in the recovery area leave their conflicts
    /// nothing to act on, so the next pass settles them with the reason; a conflict whose copy is still there stays open.
    /// </summary>
    [Fact]
    public async Task ConflictWhoseKeptCopyIsGoneIsSettledAndOneWhoseCopyIsThereStaysOpen()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "a (# Name clash 2026-10-30 keptabC #).txt", Content("a", 2));
        await world.StartDriverAsync();
        await world.PassAsync();
        var journal = world.Driver!.Journal;
        var at = DateTimeOffset.UtcNow;
        var kept = journal.Conflicts.Record(root.Id, new ConflictFacts("engine-conflict", "a.txt", "a (# Name clash 2026-10-30 keptabC #).txt", string.Empty, null, null, null, [ConflictActions.KeepBoth]), at);
        var deleted = journal.Conflicts.Record(root.Id, new ConflictFacts("engine-conflict", "b.txt", "b (# Name clash 2026-10-30 goneabC #).txt", string.Empty, null, null, null, [ConflictActions.KeepBoth]), at);
        var discarded = journal.Conflicts.Record(root.Id, new ConflictFacts(DeletionGuard.ConflictKind, "c.txt", ".ProtonDriveLinux/Recovery/20261030T000000Z-00000000/c.txt", "node", 1, "00", "11", [ConflictActions.Restore]), at);

        await world.PassAsync();

        var open = journal.Conflicts.Open(root.Id).Select(conflict => conflict.Id).ToList();
        Assert.Contains(kept, open);
        Assert.DoesNotContain(deleted, open);
        Assert.DoesNotContain(discarded, open);
    }
}
