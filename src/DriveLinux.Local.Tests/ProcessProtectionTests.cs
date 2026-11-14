using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// A sealed process is not dumpable and still reads the /proc entries the client depends on: its own status, for the
/// effective user and the umask, and its mount table, for root identity.
/// </summary>
public sealed class ProcessProtectionTests
{
    [Fact]
    public void SealedProcessIsNotDumpableAndStillReadsItsOwnProcEntries()
    {
        ProcessProtection.Seal();

        Assert.True(ProcessProtection.IsSealed);
        Assert.Contains(File.ReadLines("/proc/self/status"), line => line.StartsWith("Umask:", StringComparison.Ordinal));
        Assert.NotEmpty(File.ReadAllText("/proc/self/mountinfo"));
    }
}
