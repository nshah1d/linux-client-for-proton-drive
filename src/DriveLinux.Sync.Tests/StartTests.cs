using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>What a start costs and shows: the commits it settles again, and the state and log lines while it runs.</summary>
public sealed class StartTests
{
    /// <summary>
    /// A file revised several times, and another created and then deleted, leave commits the engine has moved past or
    /// removed. Each is recorded after the passes that made it, so a restart reopens none of them as uncertain and reads
    /// no remote folder to settle them.
    /// </summary>
    [Fact]
    public async Task CommitsLaterWritesReplacedOrRemovedAreRecordedAndARestartReopensNone()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "doc.txt", Content("doc", 1));
        world.Write("r", "gone.txt", Content("gone", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        for (var version = 2; version <= 4; version++)
        {
            world.Write("r", "doc.txt", Content("doc", version));
            await world.PassAsync();
        }

        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await world.PassAsync();

        Assert.Empty(world.Driver!.Journal.Attempts.CommitsNotSeenByEngine(root.Id));

        await world.RestartDriverAsync();
        Assert.Empty(world.Driver!.Journal.Attempts.UncertainForRoot(root.Id));
    }

    /// <summary>
    /// A root under constant change leaves commits a settled pass never saw as the node's current revision. At start, a
    /// create whose node the engine holds at a later revision, a revision a later write followed, and a create whose node
    /// the client has since removed are all recorded; only the newest write the engine has not caught up with is reopened,
    /// and no folder is read for it.
    /// </summary>
    [Fact]
    public async Task OnlyTheNewestWriteTheEngineHasNotCaughtUpWithIsReopenedAtStart()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-start-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var next = 0;
            var tree = new DriveLinux.Testing.SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new DriveLinux.Testing.SyntheticFileSystemClient<string>(
                "remote",
                tree,
                new Proton.Drive.Sdk.Sync.Shared.FileSystem.RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: true,
                deletionMovesToTrash: true);
            var folder = tree.Folder(tree.Root, "d");
            var at = DateTimeOffset.UtcNow;
            void Commit(string id, AttemptKind kind, string target, string name, string node, string revision)
            {
                at = at.AddSeconds(1);
                journal.Attempts.Dispatch(new Attempt(id, 1, kind, target, name, AttemptState.Dispatched), at);
                journal.Attempts.SettleWithResult(id, AttemptState.Committed, node, revision);
            }

            Commit("create-a", AttemptKind.CreateFile, folder.Id, "a.txt", "node-a", "a-1");
            Commit("revise-a-2", AttemptKind.CreateRevision, "node-a", string.Empty, "node-a", "a-2");
            Commit("revise-a-3", AttemptKind.CreateRevision, "node-a", string.Empty, "node-a", "a-3");
            Commit("create-b", AttemptKind.CreateFile, folder.Id, "b.txt", "node-b", "b-1");
            Commit("create-c", AttemptKind.CreateFile, folder.Id, "c.txt", "node-c", "c-1");
            Commit("revise-c-2", AttemptKind.CreateRevision, "node-c", string.Empty, "node-c", "c-2");
            var engine = new Dictionary<string, string> { ["node-a"] = "a-3", ["node-c"] = "c-1" };

            var guard = new AttemptGuard(client, new CountingInspector(new DriveLinux.Testing.SyntheticRemoteInspector(tree, client)), journal, 1, TimeProvider.System);
            var counters = new WorkCounters();
            using (WorkLedger.Attribute(counters))
            {
                await guard.ReconcileAtStartAsync(
                    node => engine.TryGetValue(node, out var revision) ? (true, revision) : (false, null),
                    Cancel,
                    removedByClient: node => node == "node-b");
            }

            Assert.Equal(["revise-c-2"], journal.Attempts.UncertainForRoot(1).Select(attempt => attempt.AttemptId).ToArray());
            Assert.Empty(journal.Attempts.CommitsNotSeenByEngine(1));
            Assert.Equal(0L, counters[WorkKind.RemoteInspections]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A start writes a line as each step begins and one with its length as it ends, and status reports the root as
    /// starting, with the step, for as long as the start runs.
    /// </summary>
    [Fact]
    public async Task AStartReportsEachStepAndItsLengthWhileTheRootReadsStarting()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "doc.txt", Content("doc", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        var lines = new List<string>();
        var seen = new List<RootStatus>();
        world.LifecycleLog = line =>
        {
            lines.Add(line);
            seen.Add(world.Driver!.LatestStatuses().Single(status => status.RootId == root.Id));
        };
        await world.RestartDriverAsync();

        Assert.Contains(lines, line => line.Contains("starting: opening saved sync data", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("starting: checking changes already sent to Proton Drive", StringComparison.Ordinal));
        Assert.Matches(@"^root \d+ .+: started in \d+\.\d s$", lines[^1]);
        Assert.All(seen, status =>
        {
            Assert.Equal(RootState.Starting, status.State);
            Assert.StartsWith("Starting: ", status.Reason, StringComparison.Ordinal);
        });
        Assert.NotEqual(RootState.Starting, world.Driver!.LatestStatuses().Single(status => status.RootId == root.Id).State);
    }
}
