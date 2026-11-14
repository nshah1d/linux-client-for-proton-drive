using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Sync;

/// <summary>
/// The local client as the engine sees it for one root: reads pass through, and every change to the local tree is
/// refused with the contract's offline error while the root is paused.
/// </summary>
/// <remarks>
/// A pause can arrive in the middle of a pass. Refusing at the moment of each request means nothing new is written after
/// the pause, work already written stays written, and the engine retries the refused requests once the root resumes.
/// </remarks>
public sealed class LocalChangeGate(IFileSystemClient<long> origin, Func<bool> paused) : FileSystemClientDecoratorBase<long>(origin)
{
    public override Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
        paused() ? Task.FromException<NodeInfo<long>>(Refusal(info)) : base.CreateDirectoryAsync(info, cancellationToken);

    public override Task<IDestinationRevision<long>> CreateFileAsync(
        NodeInfo<long> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        paused() ? Task.FromException<IDestinationRevision<long>>(Refusal(info)) : base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken);

    public override Task<IDestinationRevision<long>> CreateRevisionAsync(
        NodeInfo<long> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        paused()
            ? Task.FromException<IDestinationRevision<long>>(Refusal(info))
            : base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken);

    public override Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken) =>
        paused() ? Task.FromException(Refusal(info)) : base.MoveAsync(info, destinationInfo, cancellationToken);

    public override Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
        paused() ? Task.FromException(Refusal(info)) : base.DeleteAsync(info, cancellationToken);

    private static FileSystemClientException<long> Refusal(NodeInfo<long> info) =>
        new("This folder is paused. Nothing will be written to it", FileSystemErrorCode.Offline, info.Id);
}
