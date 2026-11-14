using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>Which failures making the state directory stop the service for good and which the unit restarts through.</summary>
public sealed class StateDirectoryLockTests
{
    /// <summary>A full disk or a spent quota passes by itself, so it is no refusal; anything else about the directory stays until someone repairs it.</summary>
    [Fact]
    public void AFullDiskWhileMakingTheStateDirectoryPassesByItself()
    {
        Assert.True(StateDirectoryLock.PassesByItself(new IOException("No space left on device", 28)));
        Assert.True(StateDirectoryLock.PassesByItself(new IOException("Disk quota exceeded", 122)));
        Assert.False(StateDirectoryLock.PassesByItself(new IOException("Not a directory", 20)));
        Assert.False(StateDirectoryLock.PassesByItself(new UnauthorizedAccessException()));
    }
}
