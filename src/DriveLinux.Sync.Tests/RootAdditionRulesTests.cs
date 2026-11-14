using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root added with exclusion rules is registered with them, so its first pass, which starts with the root, already
/// leaves out what they name on both sides; the rules are part of the plan, so a commit with other rules is a stale plan;
/// and a remote folder that holds another root's folder, as My files holds every folder of the Drive, is refused.
/// </summary>
public sealed class RootAdditionRulesTests
{
    private static readonly string[] Rules = ["/Excluded/"];

    /// <summary>
    /// The rules are in the plan and in the registry from the commit, and the first pass neither uploads the local
    /// excluded folder nor downloads the remote one, while a nested folder of the same name, which an anchored rule does
    /// not name, is synchronised.
    /// </summary>
    [Fact]
    public async Task AnAdditionsRulesHoldFromItsFirstPass()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", remote => remote.File(remote.Folder(remote.Root, "Excluded"), "web.txt", "web"u8.ToArray()));

        var (plan, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, Rules);
        var added = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel, Rules);

        Assert.Equal(Rules, plan["exclusions"]!.AsArray().Select(rule => rule!.GetValue<string>()));
        Assert.Equal(OperationState.Completed, added.State);
        var root = Assert.Single(world.Registry.Roots());
        Assert.Equal(Rules, world.Registry.ExclusionPatterns(root.Id));
        await SettleAsync(world);
        AssertExcludedFromBothSides(world, root);
    }

    /// <summary>
    /// A stop once the root is registered, before or after it starts, leaves a root the next start runs with its rules
    /// already in force, because the rules are recorded in the same transaction as the root.
    /// </summary>
    [Theory]
    [InlineData("add:registered")]
    [InlineData("add:started")]
    public async Task AStopDuringTheAdditionKeepsItsRules(string step)
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", remote => remote.File(remote.Folder(remote.Root, "Excluded"), "web.txt", "web"u8.ToArray()));
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, Rules);
        world.CrashWhen = point => point == $"step:{step}:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel, Rules));
        await world.RestartAfterCrashAsync();

        var root = Assert.Single(world.Registry.Roots());
        Assert.Equal(Rules, world.Registry.ExclusionPatterns(root.Id));
        await SettleAsync(world);
        AssertExcludedFromBothSides(world, root);
    }

    /// <summary>
    /// A commit whose rules differ from the plan's, or carry none where the plan had some, fails as a stale plan and
    /// registers nothing; a plan without rules carries no entry for them; and a refused rule stops the plan.
    /// </summary>
    [Fact]
    public async Task RulesOtherThanThePlannedOnesAreAStalePlan()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", _ => { });
        var (bare, _) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);

        // Each commit follows its own plan, so the generation it is made again at is the plan's and only the rules differ.
        var (_, digest) = await world.Driver.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, Rules);
        var other = await world.Driver.AdmitAddRootAsync("add-other", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel, ["/Other/"]);
        (_, digest) = await world.Driver.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, Rules);
        var none = await world.Driver.AdmitAddRootAsync("add-none", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);

        Assert.False(bare.ContainsKey("exclusions"));
        Assert.Equal((OperationState.Failed, OperationState.Failed), (other.State, none.State));
        Assert.StartsWith("stale_plan", other.Result, StringComparison.Ordinal);
        Assert.StartsWith("stale_plan", none.Result, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, ["../outside"]));
        Assert.StartsWith("Can't use an exclusion rule", refused.Message, StringComparison.Ordinal);
        Assert.Empty(world.Registry.Roots());
    }

    /// <summary>
    /// A root over the top of the Drive, which holds every folder in it, is refused while another root's remote folder
    /// lies beneath it, at the plan and at registration, and the registered root keeps synchronising alone.
    /// </summary>
    [Fact]
    public async Task ARemoteFolderHoldingAnotherRootsFolderIsRefused()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        Directory.CreateDirectory(world.RootPath("r"));
        var tree = world.PrepareNextRemote("r", remote => remote.Folder(remote.Root, "dir"));
        var inner = tree.FindPath(tree.Root, "dir")!;
        var first = await world.Driver!.RegisterAsync(DriveLinux.Local.LocalRootBinding.Probe(world.RootPath("r")), inner.Id, Cancel);
        Directory.CreateDirectory(world.RootPath("top"));

        var planned = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver.PlanAddRootAsync(world.RootPath("top"), tree.Root.Id, Cancel));
        var registered = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver.RegisterAsync(DriveLinux.Local.LocalRootBinding.Probe(world.RootPath("top")), tree.Root.Id, Cancel));

        Assert.Contains("contains the folder that syncs with", planned.Message, StringComparison.Ordinal);
        Assert.Contains("contains the folder that syncs with", registered.Message, StringComparison.Ordinal);
        Assert.Equal(first.Id, Assert.Single(world.Registry.Roots()).Id);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    /// <summary>
    /// A root's local client answers whether an object is excluded by the root's own rules as they stand, the rules an
    /// addition carried and then a change of rules, so a folder the client cannot open, as a drive's lost+found, is passed
    /// over exactly when those rules exclude it. How a listing passes it over is proved with the client's own tests.
    /// </summary>
    [Fact]
    public async Task ARootsLocalClientExcludesWhatTheRootsRulesExclude()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", _ => { });
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel, Rules);
        await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel, Rules);
        var root = Assert.Single(world.Registry.Roots());
        var local = world.Driver.LocalClient(root.Id);

        Assert.True(local.Excluded("Excluded", true));
        Assert.False(local.Excluded("notes/Excluded", true));
        Assert.False(local.Excluded("keep.txt", false));

        var changed = await world.Driver.AdmitSetExclusionsAsync(root.Id, ["/notes/"], "rules-notes", "{}", "test", expectedGeneration: null, Cancel);
        Assert.Equal(OperationState.Completed, changed.State);
        Assert.False(local.Excluded("Excluded", true));
        Assert.True(local.Excluded("notes", true));
    }

    private static void WriteRoot(DriverWorld world)
    {
        world.Write("a", "keep.txt", "keep"u8.ToArray());
        world.Write("a", "Excluded/secret.txt", "secret"u8.ToArray());
        world.Write("a", "notes/Excluded/nested.txt", "nested"u8.ToArray());
    }

    private static void AssertExcludedFromBothSides(DriverWorld world, RegisteredRoot root)
    {
        var remote = world.RemoteTree(root);
        Assert.NotNull(remote.FindPath(remote.Root, "keep.txt"));
        Assert.NotNull(remote.FindPath(remote.Root, "notes/Excluded/nested.txt"));
        Assert.Null(remote.FindPath(remote.Root, "Excluded/secret.txt"));
        Assert.NotNull(remote.FindPath(remote.Root, "Excluded/web.txt"));
        Assert.True(File.Exists(Path.Combine(world.RootPath("a"), "Excluded", "secret.txt")));
        Assert.False(File.Exists(Path.Combine(world.RootPath("a"), "Excluded", "web.txt")));
    }

    private static async Task SettleAsync(DriverWorld world)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            var statuses = await world.PassAsync();
            if (statuses.All(status => status.State == RootState.UpToDate) && world.Registry.Roots().All(root => world.Registry.AdoptionHolds(root.Id).Count == 0 && !world.Registry.AdoptionPending(root.Id)))
            {
                return;
            }
        }

        Assert.Fail("The roots did not settle within eight passes");
    }
}
