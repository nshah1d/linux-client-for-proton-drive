using Proton.Drive.Sdk.Sync.Shared.Adapters;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// The remote client as the engine sees it for one root: every request passes through, except that removing a remote
/// object or revision is refused while the root's local storage is unproved or the root is paused, uploaded content is
/// committed only while the root is still the registered storage on the mount it was read from, and every remote change
/// is refused while the deletion guard is holding remote events back or the root is paused.
/// </summary>
/// <remarks>
/// <para>
/// The refusal is the contract's <see cref="FileSystemErrorCode.Offline"/>, which the engine answers by treating the
/// replica as unavailable and marking nothing, so the request is attempted again once the reason has passed. The check
/// runs at the moment of commit, after any scan that produced the request.
/// </para>
/// <para>
/// A held batch can carry a web deletion the engine has not been told about. A local edit to the deleted object would
/// meet a node already in Trash, and the engine answers that by creating the file again, undoing the web deletion. No
/// create, revision, move or removal is therefore sent while anything is held.
/// </para>
/// <para>
/// An upload reads its content through a handle that keeps working after the drive is pulled out or mounted again, so
/// the read alone cannot tell. The SDK commits a revision while the content is transferred, once it has read all of it,
/// so the check sits in the content's reads: the bytes that complete the content are withheld once the root is no
/// longer verified on its pinned mount, the upload cannot commit, and it is attempted again after the root has been
/// read again on the new one. A pause does not stop the transfer, because transfers already under way finish.
/// </para>
/// <para>
/// A removal is recorded before it is sent, so that its echo in Proton's feed is known for the client's own. A removal
/// that fails may still have reached Proton, as one whose answer was lost does, so its record stays unless the object
/// reads live afterwards: then nothing was removed, and the record is withdrawn, so a later genuine web deletion of the
/// same object is guarded like any other rather than taken for an echo.
/// </para>
/// </remarks>
/// <param name="origin">The engine's remote client for the root, which every request that passes goes to.</param>
/// <param name="mayCommitRemoval">Whether a removal may be sent now: the root is unpaused and its local storage proved, as the driver checks it at the moment of the request.</param>
/// <param name="removing">Called with an object's identity before its removal is sent, so the removal is recorded first.</param>
/// <param name="mayCommitContent">Whether the root is still the registered storage on the mount its content was read from.</param>
/// <param name="remoteEventsHeld">Whether every remote change must wait: the deletion guard is holding remote events back, or the root is paused.</param>
/// <param name="stillLive">Whether an object whose removal failed reads live on the remote; an exception counts as not known.</param>
/// <param name="removalWithdrawn">Called with an object's identity when its failed removal is proved not to have happened.</param>
public sealed class DestructiveCommitGate(
    IFileSystemClient<string> origin,
    Func<bool> mayCommitRemoval,
    Action<string>? removing = null,
    Func<bool>? remoteEventsHeld = null,
    Func<bool>? mayCommitContent = null,
    Func<string, Task<bool>>? stillLive = null,
    Action<string>? removalWithdrawn = null)
    : FileSystemClientDecoratorBase<string>(origin)
{
    public override Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        Held() ? Task.FromException<IDestinationRevision<string>>(HeldFailure(info)) : Gated(base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken));

    public override Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        Held()
            ? Task.FromException<IDestinationRevision<string>>(HeldFailure(info))
            : Gated(base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken));

    public override Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Held() ? Task.FromException<NodeInfo<string>>(HeldFailure(info)) : base.CreateDirectoryAsync(info, cancellationToken);

    public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken) =>
        Held() ? Task.FromException(HeldFailure(info)) : base.MoveAsync(info, destinationInfo, cancellationToken);

    public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (!mayCommitRemoval() || Held())
        {
            return Refused(info);
        }

        Removing(info);
        return WithdrawnIfNotDone(base.DeleteAsync(info, cancellationToken), info);
    }

    public override Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (!mayCommitRemoval() || Held())
        {
            return Refused(info);
        }

        Removing(info);
        return WithdrawnIfNotDone(base.DeletePermanentlyAsync(info, cancellationToken), info);
    }

    public override Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        mayCommitRemoval() && !Held() ? base.DeleteRevisionAsync(info, cancellationToken) : Refused(info);

    /// <summary>
    /// Awaits a removal, and when it fails, withdraws its record only if the object reads live, so a removal that did reach
    /// Proton, whatever its answer, keeps the record its echo is recognised by.
    /// </summary>
    private async Task WithdrawnIfNotDone(Task removal, NodeInfo<string> info)
    {
        try
        {
            await removal.ConfigureAwait(false);
        }
        catch
        {
            if (!string.IsNullOrEmpty(info.Id) && stillLive is not null && removalWithdrawn is not null)
            {
                bool live;
                try
                {
                    live = await stillLive(info.Id).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    live = false;
                }

                if (live)
                {
                    try
                    {
                        removalWithdrawn(info.Id);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // A withdrawal that cannot be written leaves the record standing, which errs toward keeping
                        // local bytes; the removal's own failure is what the engine is told.
                    }
                }
            }

            throw;
        }
    }

    /// <summary>Records the removal before it is sent; a record that cannot be written refuses the removal for a retry.</summary>
    private void Removing(NodeInfo<string> info)
    {
        if (string.IsNullOrEmpty(info.Id))
        {
            return;
        }

        try
        {
            removing?.Invoke(info.Id);
        }
        catch (Exception exception) when (exception is not FileSystemClientException and not OperationCanceledException)
        {
            throw new FileSystemClientException<string>("Couldn't save the deletion request. It won't be sent", FileSystemErrorCode.LocalStorageError, info.Id, exception);
        }
    }

    private async Task<IDestinationRevision<string>> Gated(Task<IDestinationRevision<string>> revision) =>
        mayCommitContent is null ? await revision.ConfigureAwait(false) : new GatedRevision(await revision.ConfigureAwait(false), mayCommitContent);

    private static FileSystemClientException<string> HeldFailure(NodeInfo<string> info) =>
        new("Changes in Proton Drive are waiting while deletions are checked", FileSystemErrorCode.Offline, info.Id);

    private bool Held() => remoteEventsHeld?.Invoke() == true;

    private static Task Refused(NodeInfo<string> info) =>
        Task.FromException(new FileSystemClientException<string>(
            "Deletion in Proton Drive is waiting because this folder is paused or its drive hasn't been verified",
            FileSystemErrorCode.Offline,
            info.Id));
}

/// <summary>
/// An upload whose content is read through the gate's check of the local root, of the file being sent and of the bytes
/// against their digest, so it cannot complete, and so cannot be committed, once the root is no longer verified, the
/// file has changed since it was opened or the bytes read are not the bytes the digest was taken from. An upload
/// withheld for its root fails with the contract's offline error, which the engine retries once the root is proved
/// again; one withheld for a changed file fails as a file written too recently, which makes the engine read the file
/// again before it sends it; one with no digest fails as an integrity failure.
/// </summary>
/// <remarks>
/// The engine takes a file's digest only when the destination says it verifies checksums, and passes an empty one
/// otherwise. This revision says so whatever the remote says, so the guard always has the digest to compare against and
/// its protection does not depend on the remote's own verification.
/// </remarks>
internal sealed class GatedRevision(IDestinationRevision<string> origin, Func<bool> mayCommit) : DelegatingDestinationRevision<string>(origin)
{
    public override bool ChecksumVerificationEnabled => true;

    public override async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        // Small content is held so the SDK can rewind it and send it in one request; anything larger is streamed. Both are
        // read through the same checks.
        Stream content = (Stream?)await ReplayableGuardedContent.TryHoldAsync(source, mayCommit, expectedChecksum.Sha1, cancellationToken).ConfigureAwait(false)
            ?? new GuardedContentStream(source, mayCommit, expectedChecksum.Sha1);
        var guarded = (IRefusableContent)content;
        try
        {
            await Inner.WriteContentAsync(content, expectedChecksum, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (guarded.Reason == ContentRefusal.SourceChanged)
        {
            throw new FileRevisionProviderException(
                "The local file changed while it was being read. The upload was stopped before completion and will try again with the current file",
                FileSystemErrorCode.LastWriteTimeTooRecent,
                exception);
        }
        catch (Exception exception) when (guarded.Reason == ContentRefusal.NoDigest)
        {
            throw new FileSystemClientException<string>(
                "Couldn't verify the upload's fingerprint. The upload was stopped before completion",
                FileSystemErrorCode.IntegrityFailure,
                Inner.FileInfo.Id,
                exception);
        }
        catch (Exception exception) when (guarded.Refused)
        {
            throw new FileSystemClientException<string>(
                "The local drive could no longer be verified. The upload was stopped before completion",
                FileSystemErrorCode.Offline,
                Inner.FileInfo.Id,
                exception);
        }
    }
}
