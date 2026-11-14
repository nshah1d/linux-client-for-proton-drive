using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Looks deliberately for work that follows the tree where it should follow the change, or that grows in recovery beyond
/// what it recovers. Each case drives the local adapter, the watcher and the official engine against the synthetic remote,
/// where every unit of the client's work is counted exactly by the work ledger, and records the ledger of the phase it
/// measures with the phase's elapsed time and passes; a case run at two sizes shows how each count grows.
/// </summary>
/// <remarks>
/// They run only when DRIVE_LINUX_ADVERSARIAL names a directory, each writing its record there as one JSON file named for
/// the case, so the ordinary build never pays for them. Each asserts only that the root settles and converges; what the
/// counts show is read from the records, because a count that grows with the tree is a finding to be judged, not a
/// threshold to be tuned. Sizes come from DRIVE_LINUX_ADVERSARIAL_SIZES_MB, DRIVE_LINUX_ADVERSARIAL_SIBLINGS,
/// DRIVE_LINUX_ADVERSARIAL_TREE and DRIVE_LINUX_ADVERSARIAL_BACKLOGS where a case takes them, as comma-separated counts.
/// </remarks>
public sealed class AdversarialScalingTests
{
    /// <summary>One changed file of each size: transfer cost against metadata cost.</summary>
    [Fact]
    public async Task OneChangeToFilesOfEachSize()
    {
        var output = Output();
        var record = new JsonObject();
        foreach (var megabytes in Sizes("DRIVE_LINUX_ADVERSARIAL_SIZES_MB", [1, 40, 500]))
        {
            await using var world = new DriverWorld();
            var root = world.Register("r");
            var bytes = megabytes * 1_000_000L;
            world.Write("r", "small.txt", Content("small", 1));
            WriteLarge(world, "r", "big.bin", bytes, seed: 1);
            await world.StartDriverAsync();
            await SettleAsync(world);

            WriteLarge(world, "r", "big.bin", bytes, seed: 2);
            var phase = await MeasureAsync(world);
            phase["bytes"] = bytes;
            record[$"{megabytes}_mb"] = phase;
            Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        }

        await WriteAsync(output, "sizes", record);
    }

    /// <summary>One file changed among many siblings in one directory: any processing of the whole directory.</summary>
    [Fact]
    public async Task OneChangeAmongManySiblings()
    {
        var output = Output();
        var record = new JsonObject();
        foreach (var siblings in Sizes("DRIVE_LINUX_ADVERSARIAL_SIBLINGS", [1_000, 100_000]))
        {
            await using var world = new DriverWorld();
            var root = world.Register("r");
            var directory = Path.Combine(world.RootPath("r"), "wide");
            Directory.CreateDirectory(directory);
            for (var index = 0; index < siblings; index++)
            {
                File.WriteAllBytes(Path.Combine(directory, $"s{index:D7}"), [(byte)index]);
            }

            await world.StartDriverAsync();
            await SettleAsync(world, passes: 500);
            var quiet = await MeasureAsync(world);

            File.WriteAllBytes(Path.Combine(directory, $"s{siblings / 2:D7}"), [1, 2, 3]);
            record[$"{siblings}_siblings"] = new JsonObject { ["quiet_pass"] = quiet, ["one_change"] = await MeasureAsync(world) };
            Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        }

        await WriteAsync(output, "siblings", record);
    }

    /// <summary>One file changed at each of several depths in a chain 50 deep: repeated traversal of its ancestors.</summary>
    [Fact]
    public async Task OneChangeAtEachDepth()
    {
        var output = Output();
        await using var world = new DriverWorld();
        var root = world.Register("r");
        int[] depths = [1, 10, 25, 50];
        for (var depth = 1; depth <= depths[^1]; depth++)
        {
            world.Write("r", Path.Combine(Chain(depth), "f.bin"), Content($"depth{depth}", 1));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);
        var record = new JsonObject();
        foreach (var depth in depths)
        {
            world.Write("r", Path.Combine(Chain(depth), "f.bin"), Content($"depth{depth}", 2));
            record[$"depth_{depth}"] = await MeasureAsync(world);
        }

        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        await WriteAsync(output, "depth", record);
    }

    /// <summary>One file written 1,000 times in quick succession: coalescing, and the watcher's queue.</summary>
    [Fact]
    public async Task OneFileModifiedAThousandTimes()
    {
        var output = Output();
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "hot.bin", Content("hot", 0));
        world.Write("r", "cold.bin", Content("cold", 0));
        await world.StartDriverAsync();
        await SettleAsync(world);

        var path = Path.Combine(world.RootPath("r"), "hot.bin");
        var clock = Stopwatch.StartNew();
        for (var version = 1; version <= 1_000; version++)
        {
            File.WriteAllBytes(path, Content("hot", version));
        }

        var writing = Math.Round(clock.Elapsed.TotalSeconds, 2);
        var phase = await MeasureAsync(world);
        phase["writing_seconds"] = writing;
        Assert.Equal(Content("hot", 1_000), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "hot.bin")!.Content);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        await WriteAsync(output, "thousand_edits", new JsonObject { ["edits"] = 1_000, ["settle"] = phase });
    }

    /// <summary>
    /// 100 files modified while the directories holding them are renamed and deleted: repeated processing and contention.
    /// Twenty directories hold five files each; every file is modified, then ten directories are renamed and five removed.
    /// </summary>
    [Fact]
    public async Task EditsDuringDirectoryRenamesAndDeletions()
    {
        var output = Output();
        await using var world = new DriverWorld();
        var root = world.Register("r");
        for (var directory = 0; directory < 20; directory++)
        {
            for (var file = 0; file < 5; file++)
            {
                world.Write("r", $"d{directory:D2}/f{file}.bin", Content($"d{directory}f{file}", 1));
            }
        }

        await world.StartDriverAsync();
        await SettleAsync(world);

        var path = world.RootPath("r");
        for (var directory = 0; directory < 20; directory++)
        {
            for (var file = 0; file < 5; file++)
            {
                world.Write("r", $"d{directory:D2}/f{file}.bin", Content($"d{directory}f{file}", 2));
            }
        }

        for (var directory = 0; directory < 10; directory++)
        {
            Directory.Move(Path.Combine(path, $"d{directory:D2}"), Path.Combine(path, $"renamed{directory:D2}"));
        }

        for (var directory = 10; directory < 15; directory++)
        {
            Directory.Delete(Path.Combine(path, $"d{directory:D2}"), recursive: true);
        }

        var phase = await MeasureAsync(world);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        await WriteAsync(output, "edits_during_renames", new JsonObject { ["modified"] = 100, ["renamed_directories"] = 10, ["removed_directories"] = 5, ["settle"] = phase });
    }

    /// <summary>
    /// A backlog of new files met by a dead link, then a restart, then the link back, beside a settled tree larger than
    /// any backlog: the recovery's work against the backlog it recovers and against the tree, at two backlog sizes. A
    /// restart of the settled tree with no backlog is measured too, as the baseline the backlog's restart is read against.
    /// </summary>
    [Fact]
    public async Task BacklogThroughDisconnectionAndRestart()
    {
        var output = Output();
        var record = new JsonObject();
        var settled = Sizes("DRIVE_LINUX_ADVERSARIAL_TREE", [10_000])[0];
        record["settled_files"] = settled;
        foreach (var backlog in Sizes("DRIVE_LINUX_ADVERSARIAL_BACKLOGS", [100, 1_000]))
        {
            await using var world = new DriverWorld();
            var dead = false;
            world.RemoteClientReady += client => client.FailBeforeCommit = (operation, _) =>
            {
                if (!dead || operation is not ("create-file" or "create-folder"))
                {
                    return null;
                }

                world.Link.Failures++;
                return FileSystemErrorCode.TimedOut;
            };
            var root = world.Register("r");
            for (var index = 0; index < settled; index++)
            {
                world.Write("r", $"settled/d{index / 100:D4}/f{index % 100:D2}.bin", [(byte)index]);
            }

            await world.StartDriverAsync();
            await SettleAsync(world, passes: 500);
            await world.RestartDriverAsync();
            var restartedSettled = await MeasureAsync(world);

            for (var index = 0; index < backlog; index++)
            {
                world.Write("r", $"backlog/b{index:D5}.bin", Content($"b{index}", 1));
            }

            dead = true;
            var disconnected = await MeasureAsync(world, passes: 3, requireSettled: false);
            await world.RestartDriverAsync();
            var restartedDead = await MeasureAsync(world, passes: 2, requireSettled: false);
            dead = false;
            var recovered = await MeasureAsync(world);
            record[$"{backlog}_files"] = new JsonObject
            {
                ["restarted_with_no_backlog"] = restartedSettled,
                ["while_disconnected"] = disconnected,
                ["restarted_while_disconnected"] = restartedDead,
                ["after_reconnection"] = recovered,
            };
            Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        }

        await WriteAsync(output, "backlog_recovery", record);
    }

    /// <summary>
    /// The watcher's queue overflowed, and the remote's change feed reporting that changes were skipped: each must be
    /// recovered by one whole read of its side, with no repeated or unbounded work.
    /// </summary>
    [Fact]
    public async Task WatcherOverflowAndMissingRemoteEvents()
    {
        var output = Output();
        await using var world = new DriverWorld();
        var root = world.Register("r");
        for (var index = 0; index < 2_000; index++)
        {
            world.Write("r", $"d{index / 100:D2}/f{index % 100:D2}.bin", [(byte)index]);
        }

        world.Write("r", "a.log", Content("a", 1, 16));
        world.Write("r", "b.log", Content("b", 1, 16));
        await world.StartDriverAsync();
        await SettleAsync(world);

        var limit = int.Parse(await File.ReadAllTextAsync("/proc/sys/fs/inotify/max_queued_events", Cancel), System.Globalization.CultureInfo.InvariantCulture);
        await using (var a = new FileStream(Path.Combine(world.RootPath("r"), "a.log"), FileMode.Append))
        await using (var b = new FileStream(Path.Combine(world.RootPath("r"), "b.log"), FileMode.Append))
        {
            for (var write = 0; write <= limit; write++)
            {
                var target = write % 2 == 0 ? a : b;
                target.WriteByte((byte)write);
                await target.FlushAsync(Cancel);
            }
        }

        world.Write("r", "late.bin", Content("late", 1));
        var overflow = await MeasureAsync(world);
        var afterOverflow = await MeasureAsync(world);

        world.Events(root).PushSkipped();
        var skipped = await MeasureAsync(world);
        var afterSkipped = await MeasureAsync(world);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        await WriteAsync(output, "lost_events", new JsonObject
        {
            ["files"] = 2_004,
            ["directories"] = 21,
            ["queue_limit"] = limit,
            ["watcher_overflow"] = overflow,
            ["pass_after_overflow"] = afterOverflow,
            ["remote_events_skipped"] = skipped,
            ["pass_after_skipped"] = afterSkipped,
        });
    }

    /// <summary>The directory the records go to, or a skip when the measurement was not asked for.</summary>
    private static string Output()
    {
        var directory = Environment.GetEnvironmentVariable("DRIVE_LINUX_ADVERSARIAL");
        Assert.SkipUnless(!string.IsNullOrEmpty(directory), "The adversarial scaling cases run only when DRIVE_LINUX_ADVERSARIAL names a directory");
        Directory.CreateDirectory(directory!);
        return directory!;
    }

    private static int[] Sizes(string variable, int[] defaults) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } listed
            ? listed.Split(',').Select(part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray()
            : defaults;

    private static string Chain(int depth) => Path.Combine(Enumerable.Range(1, depth).Select(level => $"l{level:D2}").ToArray());

    /// <summary>Writes a file of the given size in pieces, its bytes fixed by the seed, without holding it in memory whole.</summary>
    private static void WriteLarge(DriverWorld world, string rootName, string relativePath, long bytes, int seed)
    {
        var random = new Random(seed);
        var piece = new byte[1 << 20];
        using var stream = new FileStream(Path.Combine(world.RootPath(rootName), relativePath), FileMode.Create, FileAccess.Write);
        for (long written = 0; written < bytes; written += piece.Length)
        {
            random.NextBytes(piece);
            stream.Write(piece, 0, (int)Math.Min(piece.Length, bytes - written));
        }
    }

    /// <summary>
    /// Passes until the root is up to date, or for exactly the given passes when settling is not required, and returns
    /// the ledger of everything those passes did with their elapsed time and count.
    /// </summary>
    private static async Task<JsonObject> MeasureAsync(DriverWorld world, int passes = 50, bool requireSettled = true)
    {
        var before = Assert.Single(world.Driver!.Work()).Total;
        var clock = Stopwatch.StartNew();
        var taken = 0;
        RootStatus status;
        do
        {
            status = Assert.Single(await world.PassAsync());
            taken++;
        }
        while ((status.State != RootState.UpToDate || !requireSettled) && taken < passes);

        if (requireSettled)
        {
            Assert.True(status.State == RootState.UpToDate, $"After {taken} passes the root is {status.State}: {status.Reason}");
        }

        var done = WorkCounters.Named(WorkCounters.Between(before, Assert.Single(world.Driver!.Work()).Total));
        var phase = new JsonObject { ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2), ["passes"] = taken, ["state"] = status.State.ToString() };
        phase["work"] = new JsonObject(done.Where(pair => pair.Value != 0).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
        return phase;
    }

    private static async Task SettleAsync(DriverWorld world, int passes = 50) => await MeasureAsync(world, passes);

    private static Task WriteAsync(string directory, string name, JsonObject record) =>
        File.WriteAllTextAsync(Path.Combine(directory, $"{name}.json"), record.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Cancel);
}
