using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Measures how the client's costs grow with the number of files in one root: a root of a given size seeded through the
/// local adapter, the watcher and the official engine into the synthetic remote; then quiet passes, a pass carrying a
/// fixed set of changes, a pass carrying exactly one change, and a whole read of the root, with memory, descriptors and
/// threads read after full collections. Seeding and the whole read are expected to grow with the tree; the quiet passes
/// and the changed passes are expected to depend on the changes alone, so their times and work across root sizes show
/// any cost in steady state that follows the tree instead. The synthetic remote lives in the same process, so memory
/// figures include it.
/// </summary>
/// <remarks>
/// It runs only when DRIVE_LINUX_ENVELOPE names a file count, and writes its readings to the file DRIVE_LINUX_ENVELOPE_OUT
/// names, so the ordinary build never pays for it. Files go a thousand to a directory and hold one byte each, so the
/// measurement follows the namespace rather than content. With DRIVE_LINUX_ENVELOPE_NAMES above one, each file on the disk
/// has that many names, spread over the directories, fewer for the few left over where the count does not divide, and the
/// count is of names: the same tree to the engine, so any difference between the two readings is what links cost. With
/// DRIVE_LINUX_ENVELOPE_DATED set to 1, every file is given an old modification time, as a dated copy has.
/// </remarks>
public sealed class EnvelopeScaleTests
{
    [Fact]
    public async Task CostsFollowTheTreeAndSettleAfterCollection()
    {
        var requested = Environment.GetEnvironmentVariable("DRIVE_LINUX_ENVELOPE");
        Assert.SkipUnless(int.TryParse(requested, out var count) && count > 0, "The envelope measurement runs only when DRIVE_LINUX_ENVELOPE names a file count");
        var output = Environment.GetEnvironmentVariable("DRIVE_LINUX_ENVELOPE_OUT") ?? Path.Combine(AppContext.BaseDirectory, $"envelope-{count}.json");
        var names = int.TryParse(Environment.GetEnvironmentVariable("DRIVE_LINUX_ENVELOPE_NAMES"), out var asked) ? asked : 1;
        var distinct = (count + names - 1) / names;
        var dated = Environment.GetEnvironmentVariable("DRIVE_LINUX_ENVELOPE_DATED") == "1";

        await using var world = new DriverWorld();
        var root = world.Register("r");
        var path = world.RootPath("r");
        var clock = Stopwatch.StartNew();
        for (var index = 0; index < count; index++)
        {
            var directory = Path.Combine(path, $"d{index / 1000:D5}");
            if (index % 1000 == 0)
            {
                Directory.CreateDirectory(directory);
            }

            var file = Path.Combine(directory, $"f{index % 1000:D3}");
            if (index < distinct)
            {
                File.WriteAllBytes(file, [(byte)index]);
                if (dated)
                {
                    File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index));
                }
            }
            else
            {
                Os.HardLink(Path.Combine(path, $"d{index % distinct / 1000:D5}", $"f{index % distinct % 1000:D3}"), file);
            }
        }

        var record = new JsonObject { ["files"] = count, ["names_per_file"] = names, ["dated"] = dated, ["directories"] = (count + 999) / 1000, ["write_seconds"] = Seconds(clock) };
        record["before"] = Reading();

        clock.Restart();
        await world.StartDriverAsync();
        record["start_seconds"] = Seconds(clock);

        clock.Restart();
        var passes = 0;
        RootStatus status;
        do
        {
            status = Assert.Single(await world.PassAsync());
            passes++;
        }
        while (status.State != RootState.UpToDate && passes < 500);
        record["seed_seconds"] = Seconds(clock);
        record["seed_passes"] = passes;
        record["seeded"] = Reading();
        Assert.True(status.State == RootState.UpToDate, $"After {passes} passes the root is {status.State}: {status.Reason}; {status.Failures.Count} failing, first {(status.Failures.Count > 0 ? status.Failures[0] : null)}; gaps {string.Join(", ", status.Coverage.Take(3))}");

        var quiet = new JsonArray();
        var work = Work(world);
        for (var pass = 0; pass < QuietPasses; pass++)
        {
            clock.Restart();
            Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
            quiet.Add(Seconds(clock));
        }

        record["quiet_pass_seconds"] = quiet;
        record["quiet_passes_work"] = Since(world, ref work);
        record["after_quiet_pass"] = Reading();

        var changed = Change(path, count, names);
        clock.Restart();
        passes = 0;
        do
        {
            status = Assert.Single(await world.PassAsync());
            passes++;
        }
        while (status.State != RootState.UpToDate && passes < 50);
        record["changes"] = changed;
        record["changed_pass_seconds"] = Seconds(clock);
        record["changed_passes"] = passes;
        record["changed_work"] = Since(world, ref work);
        record["after_changed_pass"] = Reading();
        Assert.True(status.State == RootState.UpToDate, $"After {passes} passes over the changes the root is {status.State}: {status.Reason}");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());

        // Exactly one change, so the work it costs at each root size shows directly whether a change costs the tree.
        Replace(Path.Combine(path, $"d{count / 2 / 1000:D5}", $"f{count / 2 % 1000:D3}"), [9, 9, 9, 9], names);
        clock.Restart();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        record["one_change_seconds"] = Seconds(clock);
        record["one_change_work"] = Since(world, ref work);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());

        world.Driver!.RequestLocalVerification();
        clock.Restart();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        record["whole_read_seconds"] = Seconds(clock);
        record["whole_read_work"] = Since(world, ref work);
        record["after_whole_read"] = Reading();

        Assert.Equal(count, world.RemoteTree(root).Snapshot().Count(entry => entry.Value != "dir"));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        await File.WriteAllTextAsync(output, record.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Cancel);
    }

    /// <summary>How many quiet passes are timed, so one slow pass does not stand for the steady state.</summary>
    private const int QuietPasses = 5;

    /// <summary>How many files the changed pass edits, the same at every root size.</summary>
    private const int Edited = 100;

    /// <summary>How many files the changed pass adds, the same at every root size.</summary>
    private const int Added = 50;

    /// <summary>How many files the changed pass removes, the same at every root size.</summary>
    private const int Removed = 50;

    /// <summary>
    /// Edits, adds and removes a fixed number of files spread across the root's directories, leaving the file count as it
    /// was, and returns what it did.
    /// </summary>
    private static JsonObject Change(string path, int count, int names)
    {
        var directories = (count + 999) / 1000;
        for (var index = 0; index < Edited; index++)
        {
            var file = index * (count / Edited);
            Replace(Path.Combine(path, $"d{file / 1000:D5}", $"f{file % 1000:D3}"), [(byte)file, 1, 2], names);
        }

        for (var index = 0; index < Removed; index++)
        {
            var file = index * (count / Removed) + 1;
            File.Delete(Path.Combine(path, $"d{file / 1000:D5}", $"f{file % 1000:D3}"));
        }

        for (var index = 0; index < Added; index++)
        {
            File.WriteAllBytes(Path.Combine(path, $"d{index % directories:D5}", $"added{index:D3}"), [(byte)index]);
        }

        return new JsonObject { ["edited"] = Edited, ["added"] = Added, ["removed"] = Removed };
    }

    /// <summary>
    /// Writes a file's new content. One with several names is given it as a new file at this name alone, as an editor's save
    /// gives it, so a change made at one name is a change of one name at every size.
    /// </summary>
    private static void Replace(string file, byte[] content, int names)
    {
        if (names > 1)
        {
            File.Delete(file);
        }

        File.WriteAllBytes(file, content);
    }

    private static double Seconds(Stopwatch clock) => Math.Round(clock.Elapsed.TotalSeconds, 2);

    /// <summary>The root's work ledger in total, as it stands.</summary>
    private static IReadOnlyDictionary<WorkKind, long> Work(DriverWorld world) => Assert.Single(world.Driver!.Work()).Total;

    /// <summary>The work counted since the last reading, by kind, which then becomes the last reading.</summary>
    private static JsonObject Since(DriverWorld world, ref IReadOnlyDictionary<WorkKind, long> before)
    {
        var now = Work(world);
        var done = WorkCounters.Named(WorkCounters.Between(before, now));
        before = now;
        return new JsonObject(done.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
    }

    /// <summary>The process's memory after two full blocking collections, its peak, its descriptors and its threads.</summary>
    private static JsonObject Reading()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        var status = File.ReadLines("/proc/self/status").Where(line => line.StartsWith("Vm", StringComparison.Ordinal) || line.StartsWith("Threads", StringComparison.Ordinal))
            .Select(line => line.Split(':', 2)).ToDictionary(part => part[0], part => part[1].Trim());
        return new JsonObject
        {
            ["managed_heap_bytes"] = GC.GetTotalMemory(forceFullCollection: false),
            ["rss"] = status.GetValueOrDefault("VmRSS"),
            ["peak_rss"] = status.GetValueOrDefault("VmHWM"),
            ["threads"] = status.GetValueOrDefault("Threads"),
            ["descriptors"] = Directory.GetFileSystemEntries("/proc/self/fd").Length,
        };
    }
}
