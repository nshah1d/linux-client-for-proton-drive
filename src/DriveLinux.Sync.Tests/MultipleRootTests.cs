using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Registration refuses a root that is, holds or lies inside the client's own state, and a
/// remote folder that lies inside another root's remote folder, so no two planners act on one remote tree and the
/// client never synchronises its own state.
/// </summary>
public sealed class MultipleRootTests
{
    /// <summary>A root inside the state directory, and a root holding it, are refused, and nothing is registered.</summary>
    [Fact]
    public async Task RootInOrAroundTheClientsStateIsRefused()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var inside = Path.Combine(world.StateDirectory, "inside");
        Directory.CreateDirectory(inside);

        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.RegisterAsync(LocalRootBinding.Probe(inside), "remote-inside", Cancel));
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.RegisterAsync(LocalRootBinding.Probe(world.Container), "remote-around", Cancel));
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.RegisterAsync(LocalRootBinding.Probe(world.StateDirectory), "remote-state", Cancel));
        Assert.Empty(world.Registry.Roots());
    }

    /// <summary>
    /// A second root whose remote folder lies inside the first root's remote folder is refused, and
    /// the first root keeps synchronising alone.
    /// </summary>
    [Fact]
    public async Task RemoteFolderInsideAnotherRootsIsRefused()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var (first, tree) = await world.RegisterByTreeIdentityAsync("r", remote => remote.Folder(remote.Root, "dir"));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var inner = tree.FindPath(tree.Root, "dir")!;

        Directory.CreateDirectory(world.RootPath("s"));
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.RegisterAsync(LocalRootBinding.Probe(world.RootPath("s")), inner.Id, Cancel));

        Assert.Equal(first.Id, Assert.Single(world.Registry.Roots()).Id);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    /// <summary>
    /// A plan whose remote folder may hold another root's folder is refused when that root's place in the Drive cannot be
    /// read, since nothing then proves the two apart; with the place readable, the same plan is refused for holding it.
    /// </summary>
    [Fact]
    public async Task RemoteFolderThatMayHoldAnotherRootsIsRefusedWhenItCannotBeProvedApart()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var (first, _) = await world.RegisterByTreeIdentityAsync("r", _ => { });
        var inspector = world.Inspector(first);
        inspector.Elsewhere["parent-of-r"] = [];
        Directory.CreateDirectory(world.RootPath("s"));

        inspector.AncestryUnreadableFor = id => id == first.RemoteRootId;
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("s"), "parent-of-r", Cancel));

        inspector.AncestryUnreadableFor = null;
        inspector.Elsewhere[first.RemoteRootId] = ["parent-of-r"];
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("s"), "parent-of-r", Cancel));
        Assert.Equal(first.Id, Assert.Single(world.Registry.Roots()).Id);
    }

    /// <summary>
    /// Registered roots none of which is running leave nothing to read the Drive with, so a new root's plan is refused
    /// rather than let through unproved. The root is kept from starting by a file where its state directory belongs,
    /// one of the faults that leaves a registered root unstarted and retried at every pass.
    /// </summary>
    [Fact]
    public async Task PlanIsRefusedWhenNoRegisteredRootIsRunningToProveItApart()
    {
        await using var world = new DriverWorld();
        var first = world.Register("r");
        var state = Path.Combine(world.StateDirectory, "roots", first.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, "a file where the root's state directory belongs");
        await world.StartDriverAsync();
        Assert.Throws<KeyNotFoundException>(() => world.Driver!.LocalClient(first.Id));
        Directory.CreateDirectory(world.RootPath("s"));

        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("s"), "elsewhere", Cancel));
    }

    /// <summary>
    /// Roots are passed side by side, so a root whose transfer makes no progress does not hold back another root's
    /// changes.
    /// </summary>
    [Fact]
    public async Task HealthyRootIsSynchronisedWhileAnotherIsStalledInATransfer()
    {
        await using var world = new DriverWorld();
        var stalled = world.Register("a");
        var healthy = world.Register("b");
        await world.StartDriverAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.RemoteClient(stalled).ReadGate = path => path == "big.txt" ? release.Task : null;
        world.RemoteTree(stalled).File(world.RemoteTree(stalled).Root, "big.txt", "big"u8.ToArray());
        world.Write("b", "b.txt", "b"u8.ToArray());

        var passing = world.PassAsync();
        try
        {
            // Up to two minutes: the stalled root cannot finish while it waits, so only the time a loaded machine takes to
            // pass the healthy root bounds the wait, and a tight bound fails a correct tree under load.
            for (var wait = 0; wait < 2400 && world.RemoteTree(healthy).FindPath(world.RemoteTree(healthy).Root, "b.txt") is null; wait++)
            {
                await Task.Delay(50, Cancel);
            }

            Assert.NotNull(world.RemoteTree(healthy).FindPath(world.RemoteTree(healthy).Root, "b.txt"));
            Assert.False(passing.IsCompleted);
        }
        finally
        {
            release.SetResult();
        }

        await passing;
        Assert.True(File.Exists(Path.Combine(world.RootPath("a"), "big.txt")));
    }
}
