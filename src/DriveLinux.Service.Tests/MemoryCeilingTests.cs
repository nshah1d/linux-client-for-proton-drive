using DriveLinux.Service.Remote;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The memory the service is given, read from its control group, and the files that memory can hold.</summary>
public sealed class MemoryCeilingTests : IDisposable
{
    private const long GiB = 1L << 30;

    private readonly string _hierarchy = Directory.CreateTempSubdirectory("pdl-cgroup-").FullName;

    public void Dispose() => Directory.Delete(_hierarchy, recursive: true);

    private string Membership(string group)
    {
        var path = Path.Combine(_hierarchy, "self");
        File.WriteAllText(path, $"0::/{group}\n");
        return path;
    }

    private void Set(string group, string setting, string value)
    {
        var directory = Path.Combine(_hierarchy, group);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, setting), $"{value}\n");
    }

    [Fact]
    public void TheCeilingIsTheSmallestSetOnTheGroupOrAnyAboveIt()
    {
        Set("system.slice/drive.service", "memory.high", $"{3 * GiB}");
        Set("system.slice/drive.service", "memory.max", $"{4 * GiB}");
        Set("system.slice", "memory.high", $"{2 * GiB}");
        Set("system.slice", "memory.max", "max");

        Assert.Equal(2 * GiB, MemoryCeiling.Read(Membership("system.slice/drive.service"), _hierarchy));
    }

    [Fact]
    public void TheKernelsWordForNoLimitIsNoCeiling()
    {
        Set("system.slice/drive.service", "memory.high", "max");
        Set("system.slice/drive.service", "memory.max", "max");

        Assert.Null(MemoryCeiling.Read(Membership("system.slice/drive.service"), _hierarchy));
    }

    [Fact]
    public void AHierarchyThatCannotBeReadIsNoCeiling()
    {
        Assert.Null(MemoryCeiling.Read(Path.Combine(_hierarchy, "absent"), _hierarchy));
        Assert.Null(MemoryCeiling.Read(Membership("system.slice/drive.service"), _hierarchy));

        var legacy = Path.Combine(_hierarchy, "legacy");
        File.WriteAllText(legacy, "1:name=systemd:/system.slice\n");
        Assert.Null(MemoryCeiling.Read(legacy, _hierarchy));
    }

    [Fact]
    public void AThrottleOfThreeGibibytesHoldsAboutHalfAMillionFiles() =>
        Assert.InRange(ServiceDriver.SupportedFilesWithin(3 * GiB)!.Value, 490_000, 510_000);

    /// <summary>Half of a machine of 15 GiB holds at least four fifths of a desktop machine's 1,679,488 files.</summary>
    [Fact]
    public void AnOrdinaryMachineHoldsMostOfItsOwnTree() =>
        Assert.True(ServiceDriver.SupportedFilesWithin(15 * GiB / 2) >= 1_679_488 * 4 / 5);

    [Fact]
    public void NoCeilingLeavesTheSizeUnbounded() => Assert.Null(ServiceDriver.SupportedFilesWithin(null));

    /// <summary>A two gibibyte machine throttles at one, and a small machine must still hold a useful number of files.</summary>
    [Fact]
    public void ASmallMachineKeepsHalfItsCeilingForWhatDoesNotFollowTheFiles()
    {
        Assert.Equal((int?)(GiB / 2 / ServiceDriver.BytesPerFile), ServiceDriver.SupportedFilesWithin(GiB));
        Assert.Equal((int?)(GiB / 4 / ServiceDriver.BytesPerFile), ServiceDriver.SupportedFilesWithin(GiB / 2));
    }

    /// <summary>A machine whose control groups the unified hierarchy does not show is bounded by half of what it has, as the unit throttles it.</summary>
    [Fact]
    public void HalfOfTheMachineIsReadFromItsMemoryFigure()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "MemFree:         1024 kB\nMemTotal:        2048 kB\n");
            Assert.Equal(1024 * 1024, MemoryCeiling.HalfOfTheMachine(path));
            File.WriteAllText(path, "MemFree:         1024 kB\n");
            Assert.Null(MemoryCeiling.HalfOfTheMachine(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnEnormousCeilingStaysAWholeNumberOfFiles() => Assert.Equal(int.MaxValue, ServiceDriver.SupportedFilesWithin(long.MaxValue));
}
