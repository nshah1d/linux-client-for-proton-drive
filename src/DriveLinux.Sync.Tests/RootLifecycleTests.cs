using DriveLinux.Local;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The root lifecycle: a root is added as a plan and a commit, and removed as a plan
/// that lists what stays behind and a commit that stops synchronising it while leaving both folders as they are.
/// </summary>
public sealed class RootLifecycleTests
{
    /// <summary>
    /// A folder holding more files than a root is supported with, or more directories than the user's watch limit leaves,
    /// is refused at its plan with the reason, the second saying what to raise, and nothing is registered; a folder within
    /// both is planned.
    /// </summary>
    [Fact]
    public async Task AFolderBeyondARootsLimitsIsRefusedAtItsPlan()
    {
        await using var world = new DriverWorld { SupportedFiles = 3, UserWatchLimit = () => 3 };
        await world.StartDriverAsync();
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            world.Write("many", name, "x"u8.ToArray());
        }

        world.Write("deep", "x/y/z/f", "x"u8.ToArray());
        world.Write("fits", "d/a", "x"u8.ToArray());
        world.Write("fits", "d/b", "x"u8.ToArray());

        var many = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("many"), "remote-many", Cancel));
        var deep = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("deep"), "remote-deep", Cancel));
        await world.Driver!.PlanAddRootAsync(world.RootPath("fits"), "remote-fits", Cancel);

        Assert.Contains("more than 3 files", many.Message, StringComparison.Ordinal);
        Assert.Contains("left from the system limit of 3.", deep.Message, StringComparison.Ordinal);
        Assert.Contains("fs.inotify.max_user_watches", deep.Message, StringComparison.Ordinal);
        Assert.Empty(world.Registry.Roots());
    }

    /// <summary>The user's watch limit is shared with the roots already watched, so what they hold is not there for a new one.</summary>
    [Fact]
    public async Task AFolderIsMeasuredAgainstTheWatchesTheOtherRootsLeave()
    {
        await using var world = new DriverWorld { UserWatchLimit = () => 4 };
        world.Register("held");
        var other = world.Register("other");
        world.Write("held", "a/b/f", "x"u8.ToArray());
        await world.StartDriverAsync();
        await world.PassAsync();
        world.Write("wide", "a/f", "x"u8.ToArray());

        var refused = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(other.Id, world.RootPath("wide")));

        Assert.Contains("fs.inotify.max_user_watches", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A file system mounted inside a folder is never watched or synchronised, so it costs the folder's plan nothing however much it holds.</summary>
    [Fact]
    public async Task AMountInsideAFolderCostsItsPlanNothing()
    {
        await using var world = new DriverWorld { SupportedFiles = 3, UserWatchLimit = () => 3 };
        await world.StartDriverAsync();
        world.Write("holder", "f", "x"u8.ToArray());
        var mount = Path.Combine(world.RootPath("holder"), "mounted");
        Directory.CreateDirectory(mount);
        Os.MountTmpfs(mount);
        try
        {
            foreach (var name in Enumerable.Range(0, 8).Select(index => $"d{index}"))
            {
                Directory.CreateDirectory(Path.Combine(mount, name));
                File.WriteAllBytes(Path.Combine(mount, name, "f"), "x"u8.ToArray());
            }

            await world.Driver!.PlanAddRootAsync(world.RootPath("holder"), "remote-holder", Cancel);
        }
        finally
        {
            Os.Unmount(mount);
        }
    }

    /// <summary>
    /// A rebinding is refused at its plan wherever an addition would be: onto a folder beyond the supported number of
    /// files, onto one with more directories than the user's watch limit leaves, and onto storage inside another root. The
    /// root stays bound where it was.
    /// </summary>
    [Fact]
    public async Task ARebindingIsRefusedAtItsPlanWhereAnAdditionWouldBe()
    {
        await using var world = new DriverWorld { SupportedFiles = 3, UserWatchLimit = () => 3 };
        var root = world.Register("r");
        world.Register("o");
        world.Write("o", "inner/f", "x"u8.ToArray());
        await world.StartDriverAsync();
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            world.Write("many", name, "x"u8.ToArray());
        }

        world.Write("deep", "x/y/z/f", "x"u8.ToArray());

        var many = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(root.Id, world.RootPath("many")));
        var deep = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(root.Id, world.RootPath("deep")));
        var inside = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(root.Id, Path.Combine(world.RootPath("o"), "inner")));

        Assert.Contains("plus 1 file in folders already added, exceeds the 3-file memory limit", many.Message, StringComparison.Ordinal);
        Assert.Contains("left from the system limit of 3.", deep.Message, StringComparison.Ordinal);
        Assert.Contains("overlaps", inside.Message, StringComparison.Ordinal);
        Assert.Equal(world.RootPath("r"), world.Registry.Roots().Single(candidate => candidate.Id == root.Id).Binding.Path);
    }

    /// <summary>
    /// A rebinding's commit, checked against its plan and then waiting for a pass under way, binds the storage its plan
    /// was made from even when other storage is swapped in at the path while it waits, so the swapped storage is refused at
    /// the next pass and nothing of it reaches the remote.
    /// </summary>
    [Fact]
    public async Task ARebindingBindsTheStorageItsPlanCheckedNotStorageSwappedInWhileItWaits()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        world.Write("r2", "planned.txt", Content("planned", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var (plan, digest) = world.Driver!.PlanRebind(root.Id, world.RootPath("r2"));
        var payload = new System.Text.Json.Nodes.JsonObject { ["path"] = world.RootPath("r2") }.ToJsonString();

        var commit = await SwapWhileTheCommitWaitsAsync(world, "r2", "rebind-r",
            () => world.Driver.AdmitRebindAsync(root.Id, "rebind-r", payload, "test", world.RootPath("r2"), digest, Cancel));

        Assert.Equal(OperationState.Completed, commit.State);
        Assert.Equal(plan["root_node_id"]!.GetValue<long>(), Assert.Single(world.Registry.Roots()).Binding.RootNodeId);
        Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "swapped.txt"));
    }

    /// <summary>
    /// An addition's commit, checked against its plan and then waiting for a pass under way, registers the storage its
    /// plan was made from even when other storage is swapped in at the path while it waits, so the swapped storage is
    /// refused at the new root's first pass and nothing of it reaches the remote.
    /// </summary>
    [Fact]
    public async Task AnAdditionRegistersTheStorageItsPlanCheckedNotStorageSwappedInWhileItWaits()
    {
        await using var world = new DriverWorld();
        var first = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        world.Write("a", "planned.txt", Content("planned", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.Inspector(first).Elsewhere["remote-root-a"] = [];
        world.Inspector(first).Elsewhere[first.RemoteRootId] = [];
        var (plan, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);

        var commit = await SwapWhileTheCommitWaitsAsync(world, "a", "add-a",
            () => world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel));

        Assert.Equal(OperationState.Completed, commit.State);
        var added = world.Registry.Roots().Single(candidate => candidate.Binding.Path == world.RootPath("a"));
        Assert.Equal(plan["root_node_id"]!.GetValue<long>(), added.Binding.RootNodeId);
        var statuses = await world.PassAsync();
        Assert.NotEqual(RootState.UpToDate, statuses.Single(status => status.RootId == added.Id).State);
        Assert.Null(world.RemoteTree(added).FindPath(world.RemoteTree(added).Root, "swapped.txt"));
    }

    /// <summary>
    /// A root that grows past the supported number of files after it was added is refused at its next count, before the
    /// engine learns of the new files, sends nothing of them, stays refused between counts, and runs again once a count
    /// finds it within the limit.
    /// </summary>
    [Fact]
    public async Task ARootGrownPastItsSupportedSizeIsRefusedAtItsNextCount()
    {
        await using var world = new DriverWorld { SupportedFiles = 3 };
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "b.txt", Content("b", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        world.Write("r", "c.txt", Content("c", 1));
        world.Write("r", "d.txt", Content("d", 1));
        world.Driver!.RequestLocalVerification();
        var refused = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.BeyondSupportedSize, refused.State);
        Assert.Contains("more than 3 files", refused.Reason, StringComparison.Ordinal);
        Assert.Equal(RootState.BeyondSupportedSize, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(world.RemoteEffects(root));

        File.Delete(Path.Combine(world.RootPath("r"), "d.txt"));
        world.Driver.RequestLocalVerification();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A root whose local folder is empty but whose remote folder holds more than the supported number of files is
    /// refused at its first pass before the engine takes any of them: nothing is downloaded. Once the remote folder holds
    /// few enough and the root is counted again, it synchronises.
    /// </summary>
    [Fact]
    public async Task ARemoteFolderBeyondTheSupportedSizeIsRefusedBeforeAnyOfItIsTaken()
    {
        await using var world = new DriverWorld { SupportedFiles = 2 };
        await world.StartDriverAsync();
        var (root, _) = await world.RegisterByTreeIdentityAsync("r", remote =>
        {
            remote.File(remote.Root, "a.txt", "a"u8.ToArray());
            remote.File(remote.Root, "b.txt", "b"u8.ToArray());
            remote.File(remote.Root, "c.txt", "c"u8.ToArray());
        });

        var refused = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.BeyondSupportedSize, refused.State);
        Assert.Contains("together exceed the 2 files the app has room for", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(world.RootPath("r")));
        Assert.Equal(RootState.BeyondSupportedSize, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(Directory.EnumerateFiles(world.RootPath("r")));

        world.WebDelete(root, "c.txt");
        world.Driver!.RequestLocalVerification();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(["a.txt", "b.txt"], Directory.EnumerateFiles(world.RootPath("r")).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// The supported number of files is the service's, shared by its roots: a folder that would take the roots together
    /// past it is refused at its plan, here a rebinding's, which counts every other root as an addition's does, and a root
    /// that grows past what the roots registered before it leave is refused at its next count while they run on.
    /// </summary>
    [Fact]
    public async Task TheRootsTogetherAreBoundByTheSupportedSize()
    {
        await using var world = new DriverWorld { SupportedFiles = 3 };
        var first = world.Register("a");
        world.Write("a", "1.txt", Content("a1", 1));
        world.Write("a", "2.txt", Content("a2", 1));
        var second = world.Register("b");
        world.Write("b", "1.txt", Content("b1", 1));
        await world.StartDriverAsync();
        Assert.All(await world.PassAsync(), status => Assert.Equal(RootState.UpToDate, status.State));

        world.Write("c", "1.txt", Content("c1", 1));
        world.Write("c", "2.txt", Content("c2", 1));
        var planned = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(second.Id, world.RootPath("c")));
        Assert.Contains("plus 2 files in folders already added, exceeds the 3-file memory limit", planned.Message, StringComparison.Ordinal);

        world.RemoteEffects(second);
        world.Write("b", "2.txt", Content("b2", 1));
        world.Driver!.RequestLocalVerification();
        var statuses = await world.PassAsync();

        Assert.Equal(RootState.UpToDate, statuses.Single(status => status.RootId == first.Id).State);
        var refused = statuses.Single(status => status.RootId == second.Id);
        Assert.Equal(RootState.BeyondSupportedSize, refused.State);
        Assert.Contains("plus 2 files in folders added earlier, exceeds the 3-file memory limit", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(second));
    }

    /// <summary>
    /// The count that bounds a root leaves out its recovery area, whose files the engine never holds, and runs at the
    /// start, so a root grown past the limit while the service was stopped is refused at its first pass.
    /// </summary>
    [Fact]
    public async Task TheSupportedSizeCountsWhatTheEngineHoldsFromTheStart()
    {
        await using var world = new DriverWorld { SupportedFiles = 3 };
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "b.txt", Content("b", 1));
        world.Write("r", "c.txt", Content("c", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        world.WebDelete(root, "a.txt");
        world.WebDelete(root, "b.txt");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(world.RootPath("r"), RecoveryArea.FolderName), "*.txt", SearchOption.AllDirectories).Count());
        world.Write("r", "d.txt", Content("d", 1));
        world.Write("r", "e.txt", Content("e", 1));
        world.Driver!.RequestLocalVerification();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        await world.Driver.DisposeAsync();
        world.Write("r", "f.txt", Content("f", 1));
        await world.StartDriverAsync();
        var refused = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.BeyondSupportedSize, refused.State);
        Assert.Contains("more than 3 files", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(root));
    }

    /// <summary>
    /// A removal plan for a running root whose recovery area cannot be read, here because its storage is gone, says the
    /// area was not read, rather than listing no entries as if it held none.
    /// </summary>
    [Fact]
    public async Task ARemovalPlanSaysWhenARunningRootsRecoveryAreaCannotBeRead()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Directory.Move(world.RootPath("r"), world.RootPath("r") + ".away");
        try
        {
            var (plan, _) = world.Driver!.PlanRemoveRoot(root.Id);

            Assert.Null(plan["recovery_entries"]);
            Assert.Contains("Couldn't read this folder's kept copies", plan["recovery_entries_unread"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Move(world.RootPath("r") + ".away", world.RootPath("r"));
        }
    }

    /// <summary>A root added through a plan and its commit is registered, started and synchronised.</summary>
    [Fact]
    public async Task RootAddedByPlanAndCommitSynchronises()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("a", "local.txt", "local"u8.ToArray());
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);

        var added = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);
        var root = Assert.Single(world.Registry.Roots());

        Assert.Equal(OperationState.Completed, added.State);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "local.txt"));
        Assert.Equal(added.OperationId, (await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel)).OperationId);
    }

    /// <summary>
    /// A root registered over files both sides already hold adopts each identical file, with nothing uploaded and no
    /// clash copy on either side, when the remote lists children by identity and name only, as Proton does.
    /// </summary>
    [Fact]
    public async Task RegistrationAdoptsIdenticalFilesWhenTheListingCarriesNoPaths()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client => client.ListingReportsPaths = false;
        await world.StartDriverAsync();
        world.Write("r", "same.txt", "same"u8.ToArray());
        world.Write("r", "sub/inner.txt", "inner"u8.ToArray());

        var root = await world.RegisterThroughDriverAsync("r", remote =>
        {
            remote.File(remote.Root, "same.txt", "same"u8.ToArray());
            remote.File(remote.Folder(remote.Root, "sub"), "inner.txt", "inner"u8.ToArray());
        });
        for (var pass = 0; pass < 5 && world.Registry.AdoptionHolds(root.Id).Count > 0; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "create-file");
        Assert.Equal(["same.txt", "sub", "sub/inner.txt"], world.LocalSnapshot("r").Keys);
        var tree = world.RemoteTree(root);
        Assert.Equal(["same.txt", "sub"], tree.Root.Children.Select(child => child.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A root registered over a folder holding a Proton-native document's placeholder adopts it, though Proton states no
    /// size for the document: nothing is uploaded and no clash copy appears on either side.
    /// </summary>
    [Fact]
    public async Task RegistrationAdoptsAPlaceholderTheRemoteListsWithNoSize()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client =>
        {
            client.ListingReportsPaths = false;
            client.ReportsNoSizeFor = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
        };
        await world.StartDriverAsync();
        world.Write("r", "Notes.protondoc", []);

        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "Notes.protondoc", []));
        for (var pass = 0; pass < 5 && world.Registry.AdoptionHolds(root.Id).Count > 0; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "create-file");
        Assert.Equal(["Notes.protondoc"], world.LocalSnapshot("r").Keys);
        Assert.Equal(["Notes.protondoc"], world.RemoteTree(root).Root.Children.Select(child => child.Name));
    }

    /// <summary>
    /// A placeholder holding bytes of its own when its root is adopted, as one written to before a rebinding would, is held
    /// only for comparison: the empty download differs, so the hold is released, and at every pass afterwards the local
    /// bytes are still in the folder and the document on the remote keeps its content, with no revision written over it.
    /// </summary>
    [Fact]
    public async Task APlaceholderWrittenToBeforeAdoptionKeepsItsBytesAndTheDocumentIsNeverOverwritten()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client =>
        {
            client.ListingReportsPaths = false;
            client.ReportsNoSizeFor = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
            client.RefusesRevisionsOf = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
        };
        await world.StartDriverAsync();
        world.Write("r", "Notes.protondoc", "typed"u8.ToArray());
        var localDigest = Assert.Single(world.LocalSnapshot("r").Values);

        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "Notes.protondoc", []));
        for (var pass = 0; pass < 6; pass++)
        {
            await world.PassAsync();
            Assert.Contains(localDigest, world.LocalSnapshot("r").Values);
            var tree = world.RemoteTree(root);
            Assert.Empty(tree.FindPath(tree.Root, "Notes.protondoc")!.Content);
        }

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "write-revision" && effect.Path == "Notes.protondoc");
    }

    /// <summary>
    /// A root registered over a local file whose bytes differ from a remote file listed with no size settles with both
    /// versions on both sides: the engine reads the remote file at the size it stores, the download onto the held file
    /// differs, so the hold is released, and the engine's name-clash rule keeps both.
    /// </summary>
    [Fact]
    public async Task RegistrationOverADifferingFileOfUnstatedSizeKeepsBothVersionsAndSettles()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client =>
        {
            client.ListingReportsPaths = false;
            client.ReportsNoSizeFor = name => name == "x.bin";
        };
        await world.StartDriverAsync();
        world.Write("r", "x.bin", "local"u8.ToArray());

        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "x.bin", "remote"u8.ToArray()));
        var state = RootState.Pending;
        for (var pass = 0; pass < 8 && state != RootState.UpToDate; pass++)
        {
            state = Assert.Single(await world.PassAsync()).State;
        }

        Assert.Equal(RootState.UpToDate, state);
        Assert.Empty(world.Registry.AdoptionHolds(root.Id));
        var local = world.LocalSnapshot("r").Keys.Select(name => System.Text.Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(Path.Combine(world.RootPath("r"), name)))).Order(StringComparer.Ordinal);
        var remote = world.RemoteTree(root).Root.Children.Select(child => System.Text.Encoding.UTF8.GetString(child.Content)).Order(StringComparer.Ordinal);
        Assert.Equal(["local", "remote"], local);
        Assert.Equal(["local", "remote"], remote);
    }

    /// <summary>A root whose remote folder lies inside a registered root's folder is refused at the plan, and nothing is registered.</summary>
    [Fact]
    public async Task NestedRootIsRefusedAtThePlan()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var (first, tree) = await world.RegisterByTreeIdentityAsync("r", remote => remote.Folder(remote.Root, "dir"));
        Directory.CreateDirectory(world.RootPath("s"));

        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("s"), tree.FindPath(tree.Root, "dir")!.Id, Cancel));
        await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(Path.Combine(world.RootPath("r"), "inner"), "remote-root-elsewhere", Cancel));

        Assert.Equal(first.Id, Assert.Single(world.Registry.Roots()).Id);
    }

    /// <summary>
    /// A folder reached through a bind mount is refused at the plan and at registration when it is a registered root's
    /// directory, a folder inside one or a folder holding one, though its path shares nothing with the root's, and so is
    /// another root's rebinding to it; and at the plan when it is the client's own state directory. Nothing is registered
    /// or rebound.
    /// </summary>
    [Fact]
    public async Task ARootReachedThroughABindMountIsRefused()
    {
        await using var world = new DriverWorld();
        var first = world.Register("h/r");
        var second = world.Register("t");
        await world.StartDriverAsync();
        Directory.CreateDirectory(Path.Combine(world.RootPath("h/r"), "inner"));
        string[] roots = [world.RootPath("same"), world.RootPath("inside"), world.RootPath("holder")];
        var aliases = roots.Zip(new[] { world.RootPath("h/r"), Path.Combine(world.RootPath("h/r"), "inner"), world.RootPath("h") }).Append((world.RootPath("kept"), world.StateDirectory)).ToArray();
        foreach (var (alias, source) in aliases)
        {
            Directory.CreateDirectory(alias);
            Os.BindMount(source, alias);
        }

        try
        {
            foreach (var alias in roots)
            {
                var planned = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(alias, $"remote-{Path.GetFileName(alias)}", Cancel));
                var registered = Assert.Throws<RootRegistrationException>(() => world.Registry.Register(LocalRootBinding.Probe(alias), $"remote-{Path.GetFileName(alias)}", DateTimeOffset.UtcNow));
                var rebound = Assert.Throws<RootRegistrationException>(() => world.Driver!.PlanRebind(second.Id, alias));
                Assert.All(new[] { planned.Message, registered.Message, rebound.Message }, message => Assert.Contains("overlaps the synced folder", message, StringComparison.Ordinal));
            }

            var state = await Assert.ThrowsAsync<RootRegistrationException>(() => world.Driver!.PlanAddRootAsync(world.RootPath("kept"), "remote-kept", Cancel));
            Assert.Contains("the app's saved-data folder", state.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var (alias, _) in aliases)
            {
                Os.Unmount(alias);
            }
        }

        Assert.Equal([first.Id, second.Id], world.Registry.Roots().Select(root => root.Id).Order());
        Assert.Equal(world.RootPath("t"), world.Registry.Roots().Single(root => root.Id == second.Id).Binding.Path);
    }

    /// <summary>
    /// A removed root stops synchronising, its local folder and its remote folder keep everything,
    /// its state is archived whole, and inspection lists it as retired.
    /// </summary>
    [Fact]
    public async Task RemovedRootLeavesBothFoldersAsTheyAre()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "remote.txt", "remote"u8.ToArray()));
        world.Write("r", "local.txt", "local"u8.ToArray());
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var before = world.LocalSnapshot("r");
        var (plan, digest) = world.Driver!.PlanRemoveRoot(root.Id);

        var removed = await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel);
        world.Write("r", "after.txt", "written after removal"u8.ToArray());

        Assert.Equal(OperationState.Completed, removed.State);
        Assert.Equal(world.RootPath("r"), plan["path"]!.GetValue<string>());
        Assert.Empty(world.Registry.Roots());
        Assert.Empty(await world.PassAsync());
        var retired = Assert.Single(world.Driver.RetiredRoots());
        Assert.Equal(root.Id, retired.Id);
        Assert.True(Directory.Exists(retired.Archive));
        Assert.False(Directory.Exists(Path.Combine(world.StateDirectory, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        var after = world.LocalSnapshot("r");
        Assert.True(after.Remove("after.txt"));
        Assert.Equal(before, after);
        var tree = world.RemoteTree(root);
        Assert.NotNull(tree.FindPath(tree.Root, "remote.txt"));
        Assert.NotNull(tree.FindPath(tree.Root, "local.txt"));
        Assert.Null(tree.FindPath(tree.Root, "after.txt"));
        Assert.Equal(removed.OperationId, (await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel)).OperationId);
    }

    /// <summary>A removal planned before the root moved on is refused as stale, and the root keeps running.</summary>
    [Fact]
    public async Task StaleRemovalPlanChangesNothing()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var (_, digest) = world.Driver!.PlanRemoveRoot(root.Id);
        world.Driver.Admit("pause", root.Id, "pause-r", "{}", "test", expectedGeneration: null);

        var removal = await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel);

        Assert.Equal(OperationState.Failed, removal.State);
        Assert.StartsWith("stale_plan", removal.Result, StringComparison.Ordinal);
        Assert.Single(world.Registry.Roots());
        Assert.Empty(world.Driver.RetiredRoots());
    }

    /// <summary>Removing a root cancels its waiting operations, so nothing keeps asking for passes of a root that no longer runs.</summary>
    [Fact]
    public async Task RemovalCancelsTheRootsWaitingOperations()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var reconcile = world.Driver!.Admit("reconcile", root.Id, "reconcile-r", "{}", "test", expectedGeneration: null);
        Assert.True(world.Driver.ReconcileRequested);
        var (_, digest) = world.Driver.PlanRemoveRoot(root.Id);

        await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel);

        Assert.Equal(OperationState.Cancelled, world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State);
        Assert.False(world.Driver.ReconcileRequested);
    }

    /// <summary>A retired root's identifier is never given to another root, so the journal's records for it never apply elsewhere.</summary>
    [Fact]
    public void RetiredIdentifierIsNeverReused()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "registry-retire", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var registry = new RootRegistry(Path.Combine(directory, "registry.sqlite"));
        foreach (var name in new[] { "a", "b", "c" })
        {
            Directory.CreateDirectory(Path.Combine(directory, name));
        }

        registry.Register(LocalRootBinding.Probe(Path.Combine(directory, "a")), "remote-a", DateTimeOffset.UtcNow);
        var second = registry.Register(LocalRootBinding.Probe(Path.Combine(directory, "b")), "remote-b", DateTimeOffset.UtcNow);
        registry.Retire(second.Id, Path.Combine(directory, "archive"), DateTimeOffset.UtcNow);

        var third = registry.Register(LocalRootBinding.Probe(Path.Combine(directory, "c")), "remote-c", DateTimeOffset.UtcNow);

        Assert.Equal(second.Id + 1, third.Id);
        Assert.Equal([1, third.Id], registry.Roots().Select(root => root.Id));
        Assert.Equal(second.Id, Assert.Single(registry.Retired()).Id);
    }

    /// <summary>
    /// Starts a commit from inside a running pass, lets it check its plan and wait for that pass, then moves the planned
    /// folder aside and puts other storage, holding swapped.txt, at its path before the pass ends; returns the commit's
    /// outcome once the pass has released it.
    /// </summary>
    private static async Task<OperationRecord> SwapWhileTheCommitWaitsAsync(DriverWorld world, string folder, string key, Func<Task<OperationRecord>> admit)
    {
        Task<OperationRecord>? commit = null;
        world.CrashWhen = point =>
        {
            if (commit is null && point == "remote:create-file:writing:up.bin")
            {
                commit = Task.Run(admit);
                Assert.True(SpinWait.SpinUntil(() => world.Driver!.Journal.Operations.ByKey(key) is not null, TimeSpan.FromSeconds(30)));
                // The commit checks its plan straight after admitting it, then waits for this pass to end.
                Thread.Sleep(500);
                Directory.Move(world.RootPath(folder), world.RootPath(folder) + ".planned");
                world.Write(folder, "swapped.txt", Content("swapped", 1));
            }

            return false;
        };
        world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
        await world.PassAsync();
        world.CrashWhen = null;
        Assert.NotNull(commit);
        return await commit;
    }

    /// <summary>
    /// A rebinding a stop interrupted completes at the next start only if it took effect. Storage swapped in at the same
    /// path leaves the path as it was either way, so the path cannot be what tells.
    /// </summary>
    [Fact]
    public async Task AnInterruptedRebindingAtTheSamePathCompletesOnlyIfItTookEffect()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        var payload = System.Text.Json.JsonSerializer.Serialize(new { root_id = root.Id, path = world.RootPath("r"), plan_digest = "d" });
        var untaken = world.Driver!.Journal.Operations.Admit("rebind", root.Id, "rebind-untaken", payload, "test", null, DateTimeOffset.UtcNow).Operation;
        await world.StopDriverAsync();

        await world.StartFromStateAsync(world.StateDirectory);

        Assert.Equal(OperationState.Failed, world.Driver!.Journal.Operations.Find(untaken.OperationId)!.State);

        var taken = world.Driver.Journal.Operations.Admit("rebind", root.Id, "rebind-taken", payload, "test", null, DateTimeOffset.UtcNow).Operation;
        await world.StopDriverAsync();
        using (var registry = new RootRegistry(Path.Combine(world.StateDirectory, "registry.sqlite")))
        {
            registry.Rebind(root.Id, root.Binding, taken.OperationId);
        }

        await world.StartFromStateAsync(world.StateDirectory);

        Assert.Equal(OperationState.Completed, world.Driver!.Journal.Operations.Find(taken.OperationId)!.State);
    }
}
