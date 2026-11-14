using System.Text;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Exclusion rules keep objects out of synchronisation in both directions, and excluding,
/// deleting under a rule, changing rules and restarting never delete anything on either side.
/// </summary>
public sealed class ExclusionTests
{
    /// <summary>A name rule matches at any depth, a rooted rule only from the root, and a trailing slash only folders.</summary>
    [Fact]
    public void RulesMatchAsGitignoreLinesDo()
    {
        var rules = ExclusionRules.Parse(["node_modules", "*.log", "/drafts", "build/cache", "tmp/", "docs/**/old"]);

        Assert.True(rules.IsExcluded("node_modules", isDirectory: true));
        Assert.True(rules.IsExcluded("web/app/node_modules/x/y.js", isDirectory: false));
        Assert.True(rules.IsExcluded("deep/run.log", isDirectory: false));
        Assert.True(rules.IsExcluded("drafts/a.txt", isDirectory: false));
        Assert.False(rules.IsExcluded("notes/drafts/a.txt", isDirectory: false));
        Assert.True(rules.IsExcluded("build/cache/blob", isDirectory: false));
        Assert.False(rules.IsExcluded("src/build/cache", isDirectory: true));
        Assert.True(rules.IsExcluded("tmp/x", isDirectory: false));
        Assert.False(rules.IsExcluded("tmp", isDirectory: false));
        Assert.True(rules.IsExcluded("docs/a/b/old/x.md", isDirectory: false));
        Assert.True(rules.IsExcluded("docs/old", isDirectory: true));
        Assert.False(rules.IsExcluded("logbook.txt", isDirectory: false));
        Assert.False(rules.IsExcluded(string.Empty, isDirectory: true));
    }

    /// <summary>A final <c>**</c> matches what lies inside a folder and never the folder itself, as gitignore's does.</summary>
    [Fact]
    public void AFinalGlobstarMatchesWhatLiesInsideAFolderAndNotTheFolder()
    {
        var rules = ExclusionRules.Parse(["a/**", "/deep/b/**"]);

        Assert.False(rules.IsExcluded("a", isDirectory: true));
        Assert.True(rules.IsExcluded("a/f", isDirectory: false));
        Assert.True(rules.IsExcluded("a/d/f", isDirectory: false));
        Assert.False(rules.IsExcluded("deep/b", isDirectory: true));
        Assert.True(rules.IsExcluded("deep/b/f", isDirectory: false));
    }

    /// <summary>
    /// Globstars repeated or separated match as one: any number of folders, none included, wherever they stand, at depth
    /// and through names that are not ASCII.
    /// </summary>
    [Fact]
    public void RepeatedAndSeparatedGlobstarsMatchAsOne()
    {
        var rules = ExclusionRules.Parse(["a/**/**/b", "**/x/**/y", "/c/**", "d/**/é*/**/f/"]);

        Assert.True(rules.IsExcluded("a/b", isDirectory: false));
        Assert.True(rules.IsExcluded("a/1/2/3/b", isDirectory: false));
        Assert.False(rules.IsExcluded("a/1/2/3/bb", isDirectory: false));
        Assert.True(rules.IsExcluded("x/y", isDirectory: false));
        Assert.True(rules.IsExcluded("1/x/2/3/y/z", isDirectory: false));
        Assert.False(rules.IsExcluded("1/y/x", isDirectory: false));
        Assert.True(rules.IsExcluded("c/anything", isDirectory: false));
        Assert.True(rules.IsExcluded("d/été/f", isDirectory: true));
        Assert.True(rules.IsExcluded("d/1/échos/2/f/inside.txt", isDirectory: false));
        Assert.False(rules.IsExcluded("d/1/échos/2/f", isDirectory: false));
        Assert.Equal("1/x/2/3/y", rules.ExcludedAncestor("1/x/2/3/y/z/w", isDirectory: false));
    }

    /// <summary>
    /// A rule of many globstars against a deep path that it cannot match ends at once: tried as every way of dividing
    /// the path among them, twenty globstars over sixty folders are more than 10^18 divisions. A name pattern that would
    /// make a backtracking engine retry itself is matched in time linear in the name.
    /// </summary>
    [Fact]
    public async Task ManyGlobstarsAndAnAmbiguousNameEndAtOnce()
    {
        var deep = string.Join('/', Enumerable.Range(0, 60).Select(index => $"d{index}"));
        var name = new string('a', 250);
        var rules = ExclusionRules.Parse([string.Join('/', Enumerable.Repeat("**", 20)) + "/never", string.Concat(Enumerable.Repeat("*a", 40)) + "*b"]);

        var match = Task.Run(() => (rules.IsExcluded(deep, isDirectory: false), rules.ExcludedAncestor(deep, isDirectory: false), rules.IsExcluded(name, isDirectory: false)));
        var ended = await Task.WhenAny(match, Task.Delay(TimeSpan.FromSeconds(10), Cancel));

        Assert.Same(match, ended);
        Assert.Equal((false, (string?)null, false), await match);
    }

    /// <summary>The excluded part of a path is the object a rule matches, or the highest folder above it that matches.</summary>
    [Fact]
    public void ExcludedAncestorIsTheHighestMatch()
    {
        var rules = ExclusionRules.Parse(["node_modules", "tmp/", "/drafts"]);

        Assert.Equal("web/node_modules", rules.ExcludedAncestor("web/node_modules/x/y.js", isDirectory: false));
        Assert.Equal("tmp", rules.ExcludedAncestor("tmp/a/b.txt", isDirectory: false));
        Assert.Null(rules.ExcludedAncestor("tmp", isDirectory: false));
        Assert.Equal("drafts", rules.ExcludedAncestor("drafts", isDirectory: true));
        Assert.Null(rules.ExcludedAncestor("notes/drafts/a.txt", isDirectory: false));
        Assert.Null(ExclusionRules.None.ExcludedAncestor("a.txt", isDirectory: false));
    }

    /// <summary>Rules that are blank, name the synced folder itself, hold an empty name, . or .., or match everything are refused.</summary>
    [Theory]
    [InlineData("/")]
    [InlineData("*")]
    [InlineData("**")]
    [InlineData("**/*")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData(" ")]
    public void RulesThatCannotBeHeldAreRefused(string pattern) =>
        Assert.Throws<ExclusionRuleException>(() => ExclusionRules.Parse([pattern]));

    /// <summary>A rule listed twice is refused.</summary>
    [Fact]
    public void ARuleListedTwiceIsRefused() =>
        Assert.Throws<ExclusionRuleException>(() => ExclusionRules.Parse(["build/", "build/"]));

    /// <summary>
    /// A name matches a rule only when the whole of it does, so a name ending in a newline is not the name without it; a
    /// rule beginning with ! or #, which gitignore reads as a negation or a comment, is refused with its literal spelling,
    /// and that spelling matches the name at any depth.
    /// </summary>
    [Fact]
    public void ANameMatchesOnlyWholeAndGitignoresNegationAndCommentAreRefused()
    {
        var rules = ExclusionRules.Parse(["secret", "/top", "*.log", "a/b"]);
        Assert.True(rules.IsExcluded("secret", isDirectory: false));
        Assert.False(rules.IsExcluded("secret\n", isDirectory: false));
        Assert.False(rules.IsExcluded("top\n", isDirectory: true));
        Assert.False(rules.IsExcluded("x.log\n", isDirectory: false));
        Assert.False(rules.IsExcluded("a/b\n", isDirectory: false));

        foreach (var pattern in new[] { "!keep.txt", "#notes" })
        {
            var refusal = Assert.Throws<ExclusionRuleException>(() => ExclusionRules.Parse([pattern]));
            Assert.Contains($"use **/{pattern}", refusal.Message, StringComparison.Ordinal);
            Assert.True(ExclusionRules.Parse([$"**/{pattern}"]).IsExcluded($"deep/{pattern}", isDirectory: false));
        }
    }

    /// <summary>
    /// A rule over files both sides hold keeps every byte on both sides, sends nothing to Trash or the recovery area,
    /// lists no failing item, and the rules show in the root's status.
    /// </summary>
    [Fact]
    public async Task RuleOverSynchronisedFilesKeepsBothCopies()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();

        await SetAsync(world, root, ["build"]);
        var status = await SettleAsync(world);

        Assert.Equal(["build"], status.Exclusions);
        Assert.Contains(new CoverageGap("build", CoverageGapKind.Excluded), status.Coverage);
        Assert.DoesNotContain(status.Coverage, gap => gap.RelativePath.StartsWith("build/", StringComparison.Ordinal));
        Assert.Empty(status.Failures);
        Assert.Equal(Bytes("artefact"), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "build", "artefact.bin")));
        var tree = world.RemoteTree(root);
        Assert.NotNull(tree.FindPath(tree.Root, "build/artefact.bin"));
        Assert.Empty(tree.TrashedRoots());
        Assert.Empty(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation.Contains("delete", StringComparison.Ordinal) || effect.Operation.Contains("trash", StringComparison.Ordinal));
    }

    /// <summary>Under a rule, a file deleted locally keeps its remote copy, and a file deleted on the web keeps its local copy.</summary>
    [Fact]
    public async Task DeletionsUnderARuleDoNotCross()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        await SetAsync(world, root, ["build"]);
        await SettleAsync(world);

        File.Delete(Path.Combine(world.RootPath("r"), "build", "artefact.bin"));
        world.WebDelete(root, "build/other.bin");
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        Assert.NotNull(tree.FindPath(tree.Root, "build/artefact.bin"));
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "build", "other.bin")));
        Assert.Empty(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
    }

    /// <summary>Under a rule, new files on either side stay on their own side.</summary>
    [Fact]
    public async Task NewFilesUnderARuleDoNotCross()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        await SetAsync(world, root, ["build"]);
        await SettleAsync(world);

        world.Write("r", "build/local-new.bin", Bytes("local new"));
        var tree = world.RemoteTree(root);
        var remoteNew = tree.File(tree.FindPath(tree.Root, "build")!, "remote-new.bin", Bytes("remote new"));
        world.PublishCreated(root, remoteNew);
        world.Write("r", "kept.txt", Bytes("kept changed"));
        await SettleAsync(world);

        Assert.Null(tree.FindPath(tree.Root, "build/local-new.bin"));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "build", "remote-new.bin")));
        Assert.Equal(Bytes("kept changed"), tree.FindPath(tree.Root, "kept.txt")!.Content);
    }

    /// <summary>
    /// Removing a rule adopts a file unchanged on both sides with nothing uploaded, and keeps both versions of a file
    /// changed on both sides while excluded.
    /// </summary>
    [Fact]
    public async Task RemovingARuleAdoptsUnchangedFilesAndKeepsBothEditedVersions()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        await SetAsync(world, root, ["build"]);
        await SettleAsync(world);
        world.Write("r", "build/other.bin", Bytes("edited locally"));
        world.RemoteTree(root).Write(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "build/other.bin")!, Bytes("edited on the web"));
        world.RemoteEffects(root);

        await SetAsync(world, root, [], key: "clear");
        var cleared = await SettleAsync(world);

        Assert.DoesNotContain(cleared.Coverage, gap => gap.Kind == CoverageGapKind.Excluded);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect is ("create-file", "build/artefact.bin"));
        var local = world.LocalSnapshot("r").Keys.Where(path => path.StartsWith("build/", StringComparison.Ordinal)).ToArray();
        Assert.Contains("build/artefact.bin", local);
        Assert.Equal(2, local.Count(path => path.StartsWith("build/other", StringComparison.Ordinal)));
        var versions = Directory.GetFiles(Path.Combine(world.RootPath("r"), "build"), "other*").Select(File.ReadAllBytes).Select(Encoding.UTF8.GetString).Order(StringComparer.Ordinal);
        Assert.Equal(["edited locally", "edited on the web"], versions);
        Assert.Empty(world.RemoteTree(root).TrashedRoots());
    }

    /// <summary>
    /// A file moved locally from an included folder into an excluded one has left the synchronised set: its copy on
    /// Proton goes to Proton's Trash, the moved file stays where it was put, and a whole read of both sides afterwards
    /// brings nothing back to the path it left.
    /// </summary>
    [Fact]
    public async Task LocalMoveIntoAnExcludedFolderSendsProtonsCopyToTrash()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        await SetAsync(world, root, ["build"]);
        await SettleAsync(world);

        File.Move(Path.Combine(world.RootPath("r"), "kept.txt"), Path.Combine(world.RootPath("r"), "build", "kept.txt"));
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        Assert.Null(tree.FindPath(tree.Root, "kept.txt"));
        world.Driver!.Admit("reconcile", root.Id, $"reconcile-{Guid.NewGuid():N}", "{}", "test", expectedGeneration: null);
        await SettleAsync(world);
        await SettleAsync(world);
        Assert.Null(tree.FindPath(tree.Root, "kept.txt"));
        Assert.Equal(Bytes("kept"), Assert.Single(tree.TrashedRoots(), node => node.Name == "kept.txt").Content);
        Assert.Equal(Bytes("kept"), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "build", "kept.txt")));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "kept.txt")));
    }

    /// <summary>
    /// A departure and an arrival of one object in one batch, the arrival under an excluded folder: the arrival is
    /// dropped, the departure passed on, and the excluded folder listed as shown.
    /// </summary>
    [Fact]
    public void ADepartureWhoseArrivalIsExcludedIsPassedOnAlone()
    {
        var scope = new ExclusionScope { Rules = ExclusionRules.Parse(["build"]) };
        Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogEntry<long>[] batch =
        [
            new(Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.DeletedOrMovedFrom) { Id = 5, Name = "kept.txt", Path = "kept.txt" },
            new(Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.CreatedOrMovedTo) { Id = 5, Name = "kept.txt", Path = "build/kept.txt" },
        ];

        var kept = ExcludingEventLog<long>.Filter(batch, scope, scope.Local);

        var departure = Assert.Single(kept);
        Assert.Equal((Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.DeletedOrMovedFrom, "kept.txt"), (departure.ChangeType, departure.Path));
        Assert.Equal(["build"], scope.Excluded);
    }

    /// <summary>
    /// A move into an excluded folder, reported as the watcher reports every move, by the object's identity at its new
    /// path, reaches the engine as a departure carrying the identity; a plain creation there is dropped.
    /// </summary>
    [Fact]
    public void AMoveIntoAnExcludedFolderIsPassedOnAsADeparture()
    {
        var scope = new ExclusionScope { Rules = ExclusionRules.Parse(["build"]) };
        Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogEntry<long>[] batch =
        [
            new(Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.ChangedOrMoved) { Id = 5, Name = "kept.txt", Path = "build/kept.txt" },
            new(Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.Created) { Id = 6, Name = "new.txt", Path = "build/new.txt" },
        ];

        var departure = Assert.Single(ExcludingEventLog<long>.Filter(batch, scope, scope.Local));

        Assert.Equal((Proton.Drive.Sdk.Sync.Shared.FileSystem.EventLogChangeType.DeletedOrMovedFrom, 5L), (departure.ChangeType, departure.Id));
        Assert.Null(departure.Path);
    }

    /// <summary>Rules survive a restart, and the first pass after it keeps both copies of every excluded file.</summary>
    [Fact]
    public async Task RulesHoldAcrossARestart()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        await SetAsync(world, root, ["build"]);

        await world.RestartDriverAsync();
        var status = await SettleAsync(world);

        Assert.Equal(["build"], status.Exclusions);
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "build", "artefact.bin")));
        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "build/artefact.bin"));
        Assert.Empty(world.RemoteTree(root).TrashedRoots());
    }

    /// <summary>A refused rule records nothing and changes no rule in force.</summary>
    [Fact]
    public async Task RefusedRuleRecordsNothing()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();

        var refusal = await Assert.ThrowsAsync<AdmissionRefusedException>(() => SetAsync(world, root, ["**"]));

        Assert.Equal("invalid_rule", refusal.Code);
        Assert.Empty(world.Driver!.Exclusions(root.Id));
        Assert.DoesNotContain(world.Driver.Journal.Operations.OfRoot(root.Id), operation => operation.Kind == "set_exclusions");
    }

    /// <summary>
    /// A stop after the rules are committed leaves them in force: the restart completes the operation from the registry,
    /// hides both sides before its first pass, and both copies of every excluded file stay.
    /// </summary>
    [Fact]
    public async Task RulesCommittedBeforeACrashAreInForceAfterIt()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        world.CrashWhen = point => point == "step:set_exclusions:committed:after:";

        await Assert.ThrowsAsync<CrashedException>(() => SetAsync(world, root, ["build"], key: "committed"));
        await world.RestartAfterCrashAsync();

        var operation = Assert.Single(world.Driver!.Journal.Operations.OfRoot(root.Id), operation => operation.Kind == "set_exclusions");
        Assert.Equal(OperationState.Completed, operation.State);
        Assert.Equal(["build"], world.Driver.Exclusions(root.Id));
        world.Write("r", "build/after-crash.bin", Bytes("after the crash"));
        var status = await SettleAsync(world);
        Assert.Equal(["build"], status.Exclusions);
        var tree = world.RemoteTree(root);
        Assert.Null(tree.FindPath(tree.Root, "build/after-crash.bin"));
        Assert.Equal(Bytes("artefact"), tree.FindPath(tree.Root, "build/artefact.bin")!.Content);
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "build", "artefact.bin")));
        Assert.Empty(tree.TrashedRoots());
        Assert.Empty(world.Driver.LocalClient(root.Id).Recoveries.Entries());
    }

    /// <summary>A stop after admission but before the commit fails the operation, and the root keeps the rules it had.</summary>
    [Fact]
    public async Task RulesAdmittedButNotCommittedBeforeACrashAreNotInForce()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        world.CrashWhen = point => point == "step:set_exclusions:admitted:after:";

        await Assert.ThrowsAsync<CrashedException>(() => SetAsync(world, root, ["build"], key: "admitted"));
        await world.RestartAfterCrashAsync();

        var operation = Assert.Single(world.Driver!.Journal.Operations.OfRoot(root.Id), operation => operation.Kind == "set_exclusions");
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.StartsWith("interrupted", operation.Result, StringComparison.Ordinal);
        Assert.Empty(world.Driver.Exclusions(root.Id));
        var status = await SettleAsync(world);
        Assert.Empty(status.Exclusions!);
        var tree = world.RemoteTree(root);
        Assert.Equal(Bytes("artefact"), tree.FindPath(tree.Root, "build/artefact.bin")!.Content);
        Assert.Empty(tree.TrashedRoots());
    }

    /// <summary>
    /// Stored rules a start cannot read stop the root rather than run it without them: it reports failed with the
    /// reason, and nothing on either side is synchronised, deleted or moved.
    /// </summary>
    [Fact]
    public async Task UnreadableRulesStopTheRootAndChangeNothing()
    {
        await using var world = await SyncedWorldAsync();
        var root = world.Registry.Roots().Single();
        world.Registry.SetExclusions(root.Id, ["**"], []);
        world.Write("r", "build/new.bin", Bytes("new"));

        await world.RestartDriverAsync();
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.Failed, status.State);
        Assert.Contains("matches every item", status.Reason, StringComparison.Ordinal);
        var tree = world.RemoteTree(root);
        Assert.Null(tree.FindPath(tree.Root, "build/new.bin"));
        Assert.Equal(Bytes("artefact"), tree.FindPath(tree.Root, "build/artefact.bin")!.Content);
        Assert.Empty(tree.TrashedRoots());
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "build", "artefact.bin")));
    }

    /// <summary>
    /// Removing a rule over a native document's placeholder holds the placeholder for adoption although Proton states no
    /// size for the document, so it is adopted as it stands: no copy is made beside it and nothing is created on Proton.
    /// </summary>
    [Fact]
    public async Task RemovingARuleOverAPlaceholderMakesNoCopyOfIt()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client =>
        {
            client.ListingReportsPaths = false;
            client.ReportsNoSizeFor = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
        };
        await world.StartDriverAsync();
        world.Write("r", "kept.txt", Bytes("kept"));
        world.Write("r", "docs/Notes.protondoc", []);
        var root = await world.RegisterThroughDriverAsync("r", remote =>
        {
            remote.File(remote.Root, "kept.txt", Bytes("kept"));
            remote.File(remote.Folder(remote.Root, "docs"), "Notes.protondoc", []);
        });
        await SettleAsync(world);
        await SetAsync(world, root, ["docs"]);
        await SettleAsync(world);
        world.RemoteEffects(root);

        await SetAsync(world, root, [], key: "clear");
        await SettleAsync(world);

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "create-file");
        Assert.Equal(["docs", "docs/Notes.protondoc", "kept.txt"], world.LocalSnapshot("r").Keys.Order(StringComparer.Ordinal));
        var tree = world.RemoteTree(root);
        Assert.Equal(["Notes.protondoc"], tree.FindPath(tree.Root, "docs")!.Children.Select(child => child.Name));
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task<DriverWorld> SyncedWorldAsync()
    {
        var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "kept.txt", Bytes("kept"));
        world.Write("r", "build/artefact.bin", Bytes("artefact"));
        world.Write("r", "build/other.bin", Bytes("other"));
        await world.RegisterThroughDriverAsync("r", _ => { });
        await SettleAsync(world);
        return world;
    }

    /// <summary>Admits a rule change with the arguments the control socket records, rules included.</summary>
    private static Task<OperationRecord> SetAsync(DriverWorld world, RegisteredRoot root, string[] rules, string key = "set")
    {
        var payload = new JsonObject { ["root_id"] = root.Id, ["rules"] = new JsonArray([.. rules.Select(rule => (JsonNode)rule)]) }.ToJsonString();
        return world.Driver!.AdmitSetExclusionsAsync(root.Id, rules, $"{key}-{Guid.NewGuid():N}", payload, "test", expectedGeneration: null, Cancel);
    }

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
}
