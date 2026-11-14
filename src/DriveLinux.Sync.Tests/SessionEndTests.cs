using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A session that ends, as a revoked one does, signs every root out visibly, sends nothing, drops no
/// queued work across a restart, and lets everything that waited complete once the account is signed in again.
/// </summary>
public sealed class SessionEndTests
{
    /// <summary>
    /// While the session has ended, local changes wait with nothing sent and nothing removed on either
    /// side, across a restart; signed in again, each change reaches the remote once.
    /// </summary>
    [Fact]
    public async Task EndedSessionSignsTheRootOutAndKeepsItsWorkUntilSignedInAgain()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)), ("gone.txt", Content("gone", 1)));

        world.Session.Ended = "the session was revoked";
        world.Write("r", "new.txt", Content("new", 1));
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        var status = Assert.Single(await world.PassAsync());
        Assert.Equal((RootState.SignedOut, "the session was revoked"), (status.State, status.Reason));
        Assert.Empty(world.RemoteEffects(root));

        await world.RestartDriverAsync();
        Assert.Equal(RootState.SignedOut, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(world.RemoteEffects(root));
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "new.txt")));
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "kept.txt")));

        world.Session.Ended = null;
        await SettleAsync(world, passes: 6);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        var effects = world.RemoteEffects(root);
        Assert.Single(effects, effect => effect == ("create-file", "new.txt"));
        Assert.Single(effects, effect => effect.Operation == "trash" && effect.Path.StartsWith("gone.txt", StringComparison.Ordinal));
    }

    /// <summary>
    /// A session that ends part-way through a pass, failing the request under way, leaves the root
    /// signed out rather than failed, and the interrupted upload completes once signed in again.
    /// </summary>
    [Fact]
    public async Task SessionEndingDuringAPassSignsTheRootOutRatherThanFailingIt()
    {
        await using var world = new DriverWorld();
        var endedOnce = false;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
        {
            if (operation == "create-file" && path == "during.txt" && !endedOnce)
            {
                endedOnce = true;
                world.Session.Ended = "the session ended during the pass";
            }

            // Once the session has ended, Proton answers every request with a refusal.
            return world.Session.Ended is null ? null : FileSystemErrorCode.Unknown;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "during.txt", Content("during", 1));
        var status = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.SignedOut, status.State);
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "during.txt"));

        world.Session.Ended = null;
        await SettleAsync(world, passes: 6);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "during.txt"));
    }
}
