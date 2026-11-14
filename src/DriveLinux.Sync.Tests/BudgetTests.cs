using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// When the recovery area reaches its budget, the removals and preservations that need it wait,
/// visibly, and nothing already in it is removed to make room.
/// </summary>
public sealed class BudgetTests
{
    [Fact]
    public async Task WebDeletionBeyondTheBudgetWaitsAndNothingIsPurged()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.bin", Content("a", 1)), ("b.bin", Content("b", 1)), ("keep.txt", Content("keep", 1)));
        world.Driver!.SetRecoveryBudget(3000);

        world.WebDelete(root, "a.bin");
        await SettleAsync(world);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "a.bin")));

        world.WebDelete(root, "b.bin");
        var status = Assert.Single(await world.PassAsync());

        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "b.bin")));
        var waiting = Assert.Single(status.Failures);
        Assert.Equal(("b.bin", FileSystemErrorCode.FreeSpaceExceeded), (waiting.Path, waiting.Code));
        Assert.Single(RecoveredFiles(world), path => path.EndsWith("/a.bin", StringComparison.Ordinal));

        world.Driver.SetRecoveryBudget(null);
        await SettleAsync(world, passes: 4);

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "b.bin")));
        Assert.Equal(2, RecoveredFiles(world).Count(path => path.EndsWith(".bin", StringComparison.Ordinal)));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task UniqueBytesBeyondTheBudgetHoldTheWebDeletion()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("doc.txt", Content("doc", 1)), ("keep.txt", Content("keep", 1)));
        world.Driver!.SetRecoveryBudget(1000);

        world.Write("r", "doc.txt", Content("doc", 2, 3000));
        world.WebDelete(root, "doc.txt");
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "doc.txt"), Cancel));
        Assert.Contains(status.Failures, failure => failure is { Path: "doc.txt", Code: FileSystemErrorCode.FreeSpaceExceeded });
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "write-revision");

        world.Driver.SetRecoveryBudget(null);
        await SettleAsync(world, passes: 4);

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "doc.txt")));
        var conflict = Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(Content("doc", 2, 3000), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    private static string[] RecoveredFiles(DriverWorld world)
    {
        var area = Path.Combine(world.RootPath("r"), RecoveryArea.FolderName);
        return Directory.Exists(area)
            ? Directory.GetFiles(area, "*", SearchOption.AllDirectories).Where(path => !path.EndsWith("manifest.json", StringComparison.Ordinal)).ToArray()
            : [];
    }
}
