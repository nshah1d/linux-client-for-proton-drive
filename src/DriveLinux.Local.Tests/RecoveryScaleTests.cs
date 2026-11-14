using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// Measures what the recovery area's budget costs as the area grows. For each requested size a tree of that many files is
/// moved into the area through the real client with the service's budget set, timed in tenths so the cost of the later
/// moves shows beside the earlier ones; then the budget's reading of the full area is timed on its own.
/// </summary>
/// <remarks>
/// It runs only when DRIVE_LINUX_RECOVERY_SCALE names entry counts, separated by commas, so the ordinary build never pays
/// for it, and writes its readings to the file DRIVE_LINUX_RECOVERY_SCALE_OUT names, or to recovery-scale.json beside
/// the test binaries when it names none. Files go a hundred to a directory and
/// hold one byte each, so the measurement follows the number of entries rather than their content.
/// </remarks>
public sealed class RecoveryScaleTests
{
    private const long ServiceBudget = 8L << 30;
    private const int Tenths = 10;
    private const int Readings = 5;

    [Fact]
    public async Task MassDeletionCostAgainstTheAreaSize()
    {
        var requested = Environment.GetEnvironmentVariable("DRIVE_LINUX_RECOVERY_SCALE");
        Assert.SkipUnless(!string.IsNullOrEmpty(requested), "The recovery measurement runs only when DRIVE_LINUX_RECOVERY_SCALE names entry counts");
        var counts = requested!.Split(',').Select(int.Parse).ToArray();
        var output = Environment.GetEnvironmentVariable("DRIVE_LINUX_RECOVERY_SCALE_OUT") ?? Path.Combine(AppContext.BaseDirectory, "recovery-scale.json");
        var results = new JsonArray();
        foreach (var count in counts)
        {
            using var tree = new TestTree();
            for (var index = 0; index < count; index++)
            {
                tree.Write(PathOf(index), "x");
            }

            tree.Client.Recovery.BudgetBytes = ServiceBudget;
            var tenths = new JsonArray();
            var whole = Stopwatch.StartNew();
            var tenth = Stopwatch.StartNew();
            for (var index = 0; index < count; index++)
            {
                await tree.Client.DeleteAsync(await tree.FileInfoAsync(PathOf(index)), TestTree.Cancel);
                if ((index + 1) % Math.Max(count / Tenths, 1) == 0)
                {
                    tenths.Add(tenth.Elapsed.TotalSeconds);
                    tenth.Restart();
                }
            }

            var deletion = whole.Elapsed.TotalSeconds;
            var readings = new JsonArray();
            long used = 0;
            using (var root = tree.Client.Root.OpenRoot())
            {
                for (var reading = 0; reading < Readings; reading++)
                {
                    var clock = Stopwatch.StartNew();
                    used = RecoveryArea.UsedBytes(root.Handle);
                    readings.Add(clock.Elapsed.TotalSeconds);
                }
            }

            Assert.Equal(count, used);
            Assert.Equal(count, tree.Client.Recoveries.Entries().Count);
            results.Add(new JsonObject
            {
                ["entries"] = count,
                ["deletion_seconds"] = deletion,
                ["deletion_tenths_seconds"] = tenths,
                ["used_bytes_reading_seconds"] = readings,
            });
            await File.WriteAllTextAsync(output, results.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), TestTree.Cancel);
        }
    }

    private static string PathOf(int index) => $"d{index / 100:D4}/f{index % 100:D2}";
}
