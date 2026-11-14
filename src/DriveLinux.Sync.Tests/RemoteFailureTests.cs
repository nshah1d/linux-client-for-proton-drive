using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Every way the remote can refuse or fail leaves the root visibly
/// unfinished rather than up to date, removes nothing it did not see, writes no bytes it could not verify, and frees no
/// space by emptying Trash; work the remote refused waits across a restart and completes once the remote answers.
/// </summary>
public sealed class RemoteFailureTests
{
    /// <summary>
    /// Whatever code a create keeps failing with, the root is never reported up to
    /// date while the item fails, the item is listed with that code, and everything else synchronises.
    /// </summary>
    [Theory]
    [InlineData(FileSystemErrorCode.RateLimited)]
    [InlineData(FileSystemErrorCode.ServerError)]
    [InlineData(FileSystemErrorCode.TimedOut)]
    [InlineData(FileSystemErrorCode.NetworkError)]
    [InlineData(FileSystemErrorCode.FreeSpaceExceeded)]
    [InlineData(FileSystemErrorCode.IntegrityFailure)]
    [InlineData(FileSystemErrorCode.Unknown)]
    public async Task RootWithAFailingItemIsNeverReportedUpToDate(FileSystemErrorCode code)
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "create-file" && path == "stuck.bin" ? code : null;
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "stuck.bin", Content("stuck", 1));
        world.Write("r", "fine.txt", Content("fine", 1));
        for (var pass = 0; pass < 3; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.NotEqual(RootState.UpToDate, status.State);
            if (pass > 0)
            {
                Assert.Contains(status.Failures, failure => failure.Path == "stuck.bin" && failure.Code == code);
            }
        }

        var remote = world.RemoteTree(root);
        Assert.NotNull(remote.FindPath(remote.Root, "fine.txt"));
        Assert.Null(remote.FindPath(remote.Root, "stuck.bin"));
    }

    /// <summary>
    /// With the link to the remote dead, a driver pass ends after the first item fails for want of
    /// the network, reporting the root pending with that failure, rather than retrying it on every engine pass; the next
    /// driver pass tries again, and the file is created once when the link returns.
    /// </summary>
    [Fact]
    public async Task DeadLinkEndsThePassAfterTheFirstNetworkFailure()
    {
        const FileSystemErrorCode code = FileSystemErrorCode.NetworkError;
        await using var world = new DriverWorld();
        var dead = true;
        var attempts = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "cut.bin")
            {
                return null;
            }

            attempts++;
            return dead ? code : null;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "cut.bin", Content("cut", 1));
        for (var pass = 1; pass <= 2; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.Equal(RootState.Pending, status.State);
            Assert.Contains(status.Failures, failure => failure.Path == "cut.bin" && failure.Code == code);
            Assert.Equal(pass, attempts);
        }

        dead = false;
        await SettleAsync(world, passes: 8);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "cut.bin"));
    }

    /// <summary>
    /// A run ends once the link state records a failure, as a read timing out over a dead link does,
    /// even though the item fails only as timed out; the root is reported pending, the next driver pass tries again, and
    /// the file arrives once the link returns.
    /// </summary>
    [Fact]
    public async Task LinkFailureEndsTheRunAndTheNextPassTriesAgain()
    {
        await using var world = new DriverWorld();
        var dead = true;
        var reads = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
        {
            if (operation != "read" || path != "web.bin")
            {
                return null;
            }

            reads++;
            if (!dead)
            {
                return null;
            }

            world.Link.Failures++;
            return FileSystemErrorCode.TimedOut;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.WebAdd(root, "web.bin", Content("web", 1));
        for (var pass = 1; pass <= 2; pass++)
        {
            Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);
            Assert.Equal(pass, reads);
        }

        dead = false;
        await SettleAsync(world, passes: 8);
        Assert.Equal(Content("web", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "web.bin")));
    }

    /// <summary>
    /// A lookup of the root's remote folder that fails for want of the link, as a refused certificate
    /// fails it, ends the pass before the run with the failure named and the root marked offline, so no request of the run
    /// waits out the same link; the next pass after the link returns brings the change and clears the mark.
    /// </summary>
    [Fact]
    public async Task ARootLookupThatFailsForWantOfTheLinkEndsThePassNamingIt()
    {
        await using var world = new DriverWorld();
        var dead = false;
        var reads = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, _) =>
        {
            reads += operation == "read" ? 1 : 0;
            return null;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        world.Inspector(root).RootLookup = () =>
        {
            if (!dead)
            {
                return null;
            }

            world.Link.LastFailure = "The SSL connection could not be established, see inner exception.: The remote certificate was rejected by the provided RemoteCertificateValidationCallback.";
            world.Link.Failures++;
            return RemoteLookupKind.Unreadable;
        };

        dead = true;
        reads = 0;
        world.WebAdd(root, "web.bin", Content("web", 1));
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal((RootState.Pending, true), (status.State, status.Offline));
        Assert.Contains("certificate was rejected", status.Reason, StringComparison.Ordinal);
        Assert.Equal(0, reads);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "web.bin")));

        dead = false;
        await SettleAsync(world, passes: 8);
        Assert.Equal(Content("web", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "web.bin")));
        Assert.False(Assert.Single(world.Driver!.LatestStatuses()).Offline);
    }

    /// <summary>
    /// The link count is the account's, and roots pass side by side, so another root's link failure may be counted while
    /// this root's lookup reads its folder: that pass still runs and brings the change.
    /// </summary>
    [Fact]
    public async Task ALinkFailureCountedElsewhereDuringTheRootsLookupDoesNotEndItsPass()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        var elsewhere = false;
        world.Inspector(root).RootLookup = () =>
        {
            if (elsewhere)
            {
                world.Link.LastFailure = "The SSL connection could not be established, see inner exception.: The remote certificate was rejected by the provided RemoteCertificateValidationCallback.";
                world.Link.Failures++;
            }

            return null;
        };

        elsewhere = true;
        world.WebAdd(root, "web.bin", Content("web", 1));
        var status = Assert.Single(await world.PassAsync());
        elsewhere = false;

        Assert.DoesNotContain("could not be reached", status.Reason ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(Content("web", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "web.bin")));
    }

    /// <summary>Rate limiting is waited out, and the file is created once when the remote accepts it.</summary>
    [Fact]
    public async Task RateLimitingIsWaitedOutAndTheFileIsCreatedOnce()
    {
        await using var world = new DriverWorld();
        var attempts = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "create-file" && path == "limited.bin" && ++attempts <= 3 ? FileSystemErrorCode.RateLimited : null;
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "limited.bin", Content("limited", 1));
        await SettleAsync(world, passes: 8);

        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "limited.bin"));
    }

    /// <summary>
    /// A listing that fails part-way through a folder is not read as the folder's contents, so nothing
    /// the listing did not reach is removed on either side, and the change it was reading arrives once the listing works.
    /// </summary>
    [Fact]
    public async Task ListingThatFailsPartwayRemovesNothing()
    {
        await using var world = new DriverWorld();
        var failing = false;
        world.RemoteClientReady += client => client.FailListingPartway = (path, returned) =>
            failing && path == "dir" && returned == 2 ? FileSystemErrorCode.ServerError : null;
        var files = Enumerable.Range(1, 6).Select(n => ($"dir/f{n}.txt", Content($"f{n}", 1))).ToArray();
        var root = await SyncedAsync(world, files);
        var before = world.LocalSnapshot("r");

        var tree = world.RemoteTree(root);
        failing = true;
        // The file appears with no event of its own and the feed reports lost continuity, so only a whole read of the
        // root, which lists the folder, can find it.
        tree.File(tree.FindPath(tree.Root, "dir")!, "new.txt", Content("new", 1));
        world.Events(root).PushSkipped();
        for (var pass = 0; pass < 3; pass++)
        {
            Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        }

        Assert.All(before, entry => Assert.Equal(entry.Value, world.LocalSnapshot("r")[entry.Key]));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");

        failing = false;
        world.Events(root).PushSkipped();
        await SettleAsync(world, passes: 6);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Contains("dir/new.txt", world.LocalSnapshot("r").Keys);
    }

    /// <summary>
    /// A download refused part-way, as one failing verification is, leaves the local file as
    /// it was with no partial bytes anywhere in the root, the item stays visibly unfinished across a restart, and the new
    /// revision arrives whole once the remote serves it.
    /// </summary>
    [Fact]
    public async Task DownloadRefusedPartwayLeavesTheLocalFileAsItWasUntilServedWhole()
    {
        await using var world = new DriverWorld();
        var refusing = false;
        world.RemoteClientReady += client => client.FailReadPartway = path =>
            refusing && path == "doc.bin" ? FileSystemErrorCode.IntegrityFailure : null;
        var root = await SyncedAsync(world, ("doc.bin", Content("doc", 1, 64 * 1024)));
        var original = File.ReadAllBytes(Path.Combine(world.RootPath("r"), "doc.bin"));

        refusing = true;
        world.WebEdit(root, "doc.bin", Content("doc", 2, 64 * 1024));
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        }

        Assert.Equal(original, File.ReadAllBytes(Path.Combine(world.RootPath("r"), "doc.bin")));
        Assert.Empty(TemporaryFiles(world));

        await world.RestartDriverAsync();
        Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(world.RootPath("r"), "doc.bin")));

        refusing = false;
        await SettleAsync(world, passes: 6);
        Assert.Equal(Content("doc", 2, 64 * 1024), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "doc.bin")));
        Assert.Empty(TemporaryFiles(world));
    }

    /// <summary>
    /// A new file whose download is refused at once leaves nothing at its name, and arrives once the
    /// remote serves it.
    /// </summary>
    [Fact]
    public async Task NewFileRefusedAtOnceLeavesNothingAtItsName()
    {
        await using var world = new DriverWorld();
        var refusing = true;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            refusing && operation == "read" && path == "web.bin" ? FileSystemErrorCode.IntegrityFailure : null;
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.WebAdd(root, "web.bin", Content("web", 1));
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        }

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "web.bin")));
        Assert.Empty(TemporaryFiles(world));

        refusing = false;
        await SettleAsync(world, passes: 6);
        Assert.Equal(Content("web", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "web.bin")));
    }

    /// <summary>
    /// While the remote refuses new content for want of space, with removed files in its Trash,
    /// nothing is deleted for good to make room and the Trash is left as it was.
    /// </summary>
    [Fact]
    public async Task QuotaRefusalNeverEmptiesTrashToMakeRoom()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "create-file" && path == "new.bin" ? FileSystemErrorCode.FreeSpaceExceeded : null;
        var root = await SyncedAsync(world, ("old.bin", Content("old", 1)), ("kept.txt", Content("kept", 1)));

        File.Delete(Path.Combine(world.RootPath("r"), "old.bin"));
        await SettleAsync(world);
        var client = world.RemoteClient(root);
        var trashed = client.Trash.ToArray();
        Assert.Contains("old.bin", trashed);

        world.Write("r", "new.bin", Content("new", 1));
        for (var pass = 0; pass < 3; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.NotEqual(RootState.UpToDate, status.State);
        }

        Assert.Equal(trashed, client.Trash.ToArray());
        Assert.Equal(0, client.Calls.GetValueOrDefault("DeletePermanentlyAsync"));
        Assert.Equal(0, client.Calls.GetValueOrDefault("DeleteRevisionAsync"));
        Assert.Empty(world.Trash(root).Purged);
    }

    private static string[] TemporaryFiles(DriverWorld world) =>
        [.. Directory.EnumerateFiles(world.RootPath("r"), ".~*", SearchOption.AllDirectories)
            .Where(path => !path.Contains("/.ProtonDriveLinux/", StringComparison.Ordinal))];

    /// <summary>
    /// A removal Proton answers as done but never applies is found by the next remote whole read, here a reconcile's: the
    /// object Proton still holds comes back to the root, so both sides again agree on what Proton holds.
    /// </summary>
    [Fact]
    public async Task ARemovalProtonNeverAppliedIsFoundByTheRemoteWholeRead()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteClient(root).IgnoresDeletions = true;
        File.Delete(Path.Combine(world.RootPath("r"), "a.txt"));
        await world.PassAsync();
        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "a.txt"));
        world.RemoteClient(root).IgnoresDeletions = false;

        world.Driver!.Admit("reconcile", root.Id, "reconcile-reads-whole", "{}", "test", expectedGeneration: null);
        await world.PassAsync();

        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "a.txt")));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }
}
