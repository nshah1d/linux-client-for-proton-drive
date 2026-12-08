using DriveLinux.Service.Remote;
using Proton.Drive.Sdk;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The SDK's feature flags as the client sets them: the small-file route on, everything else off.</summary>
public sealed class SmallUploadFeatureFlagsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The small-file route is the one flag answered as enabled.</summary>
    [Fact]
    public async Task SmallFileRouteIsOn() =>
        Assert.True(await SmallUploadFeatureFlags.Instance.IsEnabledAsync(FeatureFlags.DriveSmallFileUpload, Cancel));

    /// <summary>Any other name is off, a name differing only in case and an empty one included, so a flag a later SDK adds stays off.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("driveSmallFileUpload")]
    [InlineData("DRIVESMALLFILEUPLOAD")]
    [InlineData("DriveSmallFileUpload ")]
    [InlineData("DrivePhotosUploadV2")]
    public async Task EveryOtherFlagIsOff(string name) =>
        Assert.False(await SmallUploadFeatureFlags.Instance.IsEnabledAsync(name, Cancel));
}
