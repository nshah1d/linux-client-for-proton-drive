using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A file changed after the engine took its digest and before its upload finished reading it is never committed under a
/// digest its bytes do not have, whether or not the remote compares what it received with that digest as Proton's
/// uploader does: the client's own guard withholds the content's last bytes once the file is no longer as it was opened
/// or the bytes read are not the bytes the digest was taken from, and the commit gate asks the engine for that digest
/// whatever the remote says about its own verification.
/// The attempt is recorded as not committed, and the next passes upload the file once, with the bytes it holds when it
/// is read again.
/// </summary>
public sealed class ChangeDuringUploadTests
{
    [Theory]
    [InlineData(256 * 1024, true)]
    [InlineData(512 * 1024, true)]
    [InlineData(256 * 1024, false)]
    [InlineData(512 * 1024, false)]
    public async Task FileChangedWhileItsUploadIsReadIsNeverCommittedTorn(int changedSize, bool remoteVerifiesDigests)
    {
        await using var world = new DriverWorld { RemoteVerifiesDigests = remoteVerifiesDigests };
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        var path = Path.Combine(world.RootPath("r"), "up.bin");
        var changed = false;
        world.CrashWhen = point =>
        {
            if (!changed && point == "remote:create-file:writing:up.bin")
            {
                changed = true;
                File.WriteAllBytes(path, Content("up", 2, changedSize));
            }

            return false;
        };

        world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
        var states = new List<RootState>();
        for (var pass = 0; pass < 6; pass++)
        {
            var state = Assert.Single(await world.PassAsync()).State;
            states.Add(state);
            if (state == RootState.UpToDate)
            {
                Assert.True(
                    world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin")?.Content is { } held && held.SequenceEqual(Content("up", 2, changedSize)),
                    $"A pass reported the root up to date while the remote did not hold the file's final bytes; states {string.Join(", ", states)}");
                break;
            }
        }

        Assert.True(changed);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Equal(Content("up", 2, changedSize), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin")!.Content);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "up.bin"));
        var attempts = world.Driver!.Journal.Attempts.All(root.Id).Where(attempt => attempt.Name == "up.bin").Select(attempt => attempt.State).ToArray();
        Assert.Equal([AttemptState.NotCommitted, AttemptState.Committed], attempts);
    }
}
