using Proton.Drive.Sdk;
using Proton.Sdk.Configuration;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The SDK's feature flags as this client sets them: the small-file route alone is on, so a file under 128 KiB is sent
/// with its metadata and commit in one request rather than a draft, a block and a commit. Every other name answers
/// false, so a flag a later SDK introduces stays off until it has been read and chosen.
/// </summary>
/// <remarks>
/// A small create whose answer is lost is not sent again blindly: the request carries the same signed attempt
/// identifier as the three-step route, so the attempt guard adopts what it committed.
/// </remarks>
internal sealed class SmallUploadFeatureFlags : IFeatureFlagProvider
{
    public static readonly IFeatureFlagProvider Instance = new SmallUploadFeatureFlags();

    private SmallUploadFeatureFlags()
    {
    }

    public Task<bool> IsEnabledAsync(string flagName, CancellationToken cancellationToken) =>
        Task.FromResult(string.Equals(flagName, FeatureFlags.DriveSmallFileUpload, StringComparison.Ordinal));
}
