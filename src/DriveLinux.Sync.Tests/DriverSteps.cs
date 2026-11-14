using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>The steps a driver test begins and ends with: a root synchronised from given files, and passes run until it settles.</summary>
internal static class DriverSteps
{
    /// <summary>
    /// Registers the root <c>r</c> holding <paramref name="files"/>, starts the driver, requires its first pass to leave the
    /// root up to date, and takes the remote effects so far, so a test reads only the effects of what it does next.
    /// </summary>
    public static async Task<RegisteredRoot> SyncedAsync(DriverWorld world, params (string Path, byte[] Content)[] files)
    {
        var root = world.Register("r");
        foreach (var (path, content) in files)
        {
            world.Write("r", path, content);
        }

        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);
        return root;
    }

    /// <summary>Runs passes until the one root is up to date, and fails the test if it is not after <paramref name="passes"/>.</summary>
    public static async Task SettleAsync(DriverWorld world, int passes = 3)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            if (Assert.Single(await world.PassAsync()).State == RootState.UpToDate)
            {
                return;
            }
        }

        Assert.Fail($"the root did not settle within {passes} driver passes");
    }
}
