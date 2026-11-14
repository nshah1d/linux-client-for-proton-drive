using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Nodes.Download;
using Proton.Drive.Sdk.Nodes.Upload;
using Proton.Drive.Sdk.Nodes.Upload.Verification;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Sdk.Api;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Maps what the SDK throws to the engine's file-system error codes, so the engine's own retry, conflict and integrity
/// rules see a remote failure as the contract describes it. The table follows the Windows client's mapping for the
/// same SDK. An integrity or decryption failure is always reported as one and never as success; anything unrecognised
/// is Unknown, which the attempt guard treats as an outcome it cannot assume. A refusal at the account's role is
/// unauthorised access, which commits nothing, so the attempt guard settles it and the driver ends its run there. Cancellation
/// is never mapped.
/// </summary>
internal static class RemoteErrors
{
    // Proton's API response codes, which the SDK keeps internal: Proton.Drive.Sdk.Api.DriveApiResponseCodes.
    public const int NotEnoughPermissions = 2011;
    private const int NotEnoughPermissionsToGrantPermissions = 2026;
    private const int AlreadyExists = 2500;
    public const int DoesNotExist = 2501;
    private const int InsufficientQuota = 200_001;
    private const int InsufficientSpace = 200_002;
    private const int InsufficientVolumeQuota = 200_100;
    private const int TooManyChildren = 200_300;

    /// <summary>Whether an exception is one the map translates; cancellation and the contract's own exceptions are not.</summary>
    public static bool Maps(Exception exception) =>
        exception is not (OperationCanceledException or FileSystemClientException) || exception is TaskCanceledException { InnerException: TimeoutException };

    public static FileSystemClientException<string> Map(Exception exception, string? objectId)
    {
        var code = exception switch
        {
            NodeWithSameNameExistsException => FileSystemErrorCode.DuplicateName,
            NodeNotFoundException or ParentFolderNotFoundException => FileSystemErrorCode.ObjectNotFound,
            DataIntegrityException or IntegrityException or CompletedDownloadManifestVerificationException
                or NodeKeyAndSessionKeyMismatchException or SessionKeyAndDataPacketMismatchException
                or NodeMetadataDecryptionException or FileContentsDecryptionException or CryptographicException => FileSystemErrorCode.IntegrityFailure,
            TooManyRequestsException => FileSystemErrorCode.RateLimited,
            TransferLinkFailedException => FileSystemErrorCode.NetworkError,
            ProtonApiException api => FromApiCode(api.Code, api.TransportCode),
            ValidationException { Code: { } validationCode } => FromApiCode(validationCode, null),
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError or HttpRequestError.SecureConnectionError } => FileSystemErrorCode.NetworkError,
            HttpRequestException { InnerException: SocketException } => FileSystemErrorCode.NetworkError,
            HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded } => FileSystemErrorCode.ServerError,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => FileSystemErrorCode.RateLimited,
            HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout } => FileSystemErrorCode.TimedOut,
            HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => FileSystemErrorCode.ServerError,
            TimeoutException or TaskCanceledException { InnerException: TimeoutException } => FileSystemErrorCode.TimedOut,
            _ => FileSystemErrorCode.Unknown,
        };

        return new FileSystemClientException<string>($"{code}: {FailureText.Describe(exception)}", code, objectId, exception);
    }

    private static FileSystemErrorCode FromApiCode(int code, int? transportCode) => code switch
    {
        AlreadyExists => FileSystemErrorCode.DuplicateName,
        DoesNotExist => FileSystemErrorCode.ObjectNotFound,
        NotEnoughPermissions or NotEnoughPermissionsToGrantPermissions => FileSystemErrorCode.UnauthorizedAccess,
        InsufficientQuota or InsufficientSpace or InsufficientVolumeQuota => FileSystemErrorCode.FreeSpaceExceeded,
        TooManyChildren => FileSystemErrorCode.TooManyChildren,
        _ when transportCode == (int)HttpStatusCode.TooManyRequests => FileSystemErrorCode.RateLimited,
        _ when transportCode >= 500 => FileSystemErrorCode.ServerError,
        _ => FileSystemErrorCode.Unknown,
    };
}

/// <summary>A JSON value read back from a revision's signed metadata, tolerant of any shape the property may hold.</summary>
internal static class SignedMetadata
{
    /// <summary>The additional metadata property under which this client signs its attempt identifier into a revision.</summary>
    public const string AttemptProperty = "DriveLinuxAttempt";

    public static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
