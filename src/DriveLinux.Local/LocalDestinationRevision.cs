using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;

namespace DriveLinux.Local;

/// <summary>
/// A file being written by a download: a new file, or a new revision of an existing one. The content goes to a hidden
/// temporary file beside the target through a <see cref="Publication"/>, which only becomes the target in one rename
/// after the content is complete, flushed and verified, so the target path never holds partial content.
/// </summary>
/// <remarks>
/// <para>
/// The commit re-opens and re-verifies the root and the parent directory, so a root that disappeared or was replaced
/// during the transfer receives nothing.
/// </para>
/// <para>
/// A revision exchanges the new file with the original atomically. If the engine asked for a backup, or the original
/// changed after it was checked, the previous object is kept beside the new one under an edit-conflict name, which then
/// synchronises as a new file. Otherwise it is removed: the engine asks for a backup whenever both sides changed, and
/// the checks before and after the exchange found no local change since the engine last read the file.
/// </para>
/// </remarks>
internal sealed class LocalDestinationRevision : IDestinationRevision<long>
{
    private readonly LinuxFileSystemClient _client;
    private readonly Located _parent;
    private readonly string _name;
    private readonly Publication _publication;
    private readonly OriginalFile? _original;
    private readonly bool _backupRequested;
    private readonly DateTime _lastWriteTime;
    private readonly bool _adoptExisting;
    private HandleStream? _content;
    private bool _committed;

    /// <summary>The written file's identity, read while its handle was open, which the commit's receipt records.</summary>
    private long _writtenIdentity;

    /// <summary>The journal's record of the temporary file, ended once it is committed into place or removed.</summary>
    private long? _temporaryRecord;

    private LocalDestinationRevision(
        LinuxFileSystemClient client,
        Located parent,
        string name,
        Publication publication,
        OriginalFile? original,
        bool backupRequested,
        DateTime lastWriteTime,
        NodeInfo<long> target,
        bool adoptExisting)
    {
        _client = client;
        _adoptExisting = adoptExisting;
        _parent = parent;
        _name = name;
        _publication = publication;
        _original = original;
        _backupRequested = backupRequested;
        _lastWriteTime = lastWriteTime;
        FileInfo = target.Copy().WithId(original?.Id ?? default);
    }

    public NodeInfo<long> FileInfo { get; }

    public NodeInfo<long> BackupInfo { get; set; } = NodeInfo<long>.Empty();

    public bool ImmediateHydrationRequired => true;

    public bool ChecksumVerificationEnabled => true;

    public bool CanGetContentStream => true;

    /// <summary>Creates the temporary file in <paramref name="parent"/>, taking ownership of the parent.</summary>
    /// <param name="client">The root's local client, whose commit log records the temporary file.</param>
    /// <param name="parent">The opened folder the download lands in.</param>
    /// <param name="name">The name the download is committed under.</param>
    /// <param name="tempName">The name of the temporary file the download is written to; one already taken refuses the download as a sharing violation.</param>
    /// <param name="original">The file at <paramref name="name"/> as it stood when the revision began, or null for a new file.</param>
    /// <param name="backupRequested">Whether the previous file is kept as a backup at commit even when it did not change meanwhile.</param>
    /// <param name="lastWriteTime">The modification time the committed file takes, or the default to leave the one writing gave it.</param>
    /// <param name="target">The engine's description of the file, which <see cref="FileInfo"/> is made from.</param>
    /// <param name="adoptExisting">
    /// The target name holds a file held back for adoption: at commit it is kept, and the download discarded, if the two
    /// are byte for byte identical.
    /// </param>
    public static LocalDestinationRevision Begin(
        LinuxFileSystemClient client,
        Located parent,
        string name,
        string tempName,
        OriginalFile? original,
        bool backupRequested,
        DateTime lastWriteTime,
        NodeInfo<long> target,
        bool adoptExisting)
    {
        Publication publication;
        try
        {
            publication = Publication.Begin(parent.Handle, tempName);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.SharingViolation, original?.Id ?? default, "The temporary file name is already taken", exception);
        }

        var revision = new LocalDestinationRevision(client, parent, name, publication, original, backupRequested, lastWriteTime, target, adoptExisting);

        // Recorded once the file exists and before anything is written to it, so a crash from here on leaves a record by
        // which the next start removes the file.
        if (client.CommitLog is { } log)
        {
            try
            {
                revision._temporaryRecord = log.BeginTemporary(parent.RelativePath, tempName, LocalIdentity.Compose(Linux.Stat(publication.File).Inode, Linux.Generation(publication.File)));
            }
            catch
            {
                // Without its record the file could outlive a crash unnoticed, so the download does not begin.
                publication.Dispose();
                throw;
            }
        }

        return revision;
    }

    public Stream GetContentStream()
    {
        if (_content is not null)
        {
            throw new InvalidOperationException("Content can be written only once");
        }

        _content = new HandleStream(_publication.File, writable: true);
        return _content;
    }

    public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        var destination = GetContentStream();
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var objectId = _original?.Id ?? default;

        if (_lastWriteTime != default)
        {
            Linux.SetModificationTime(_publication.File, _lastWriteTime);
        }

        _publication.Flush();
        var digest = await VerifyChecksumAsync(expectedChecksum, cancellationToken).ConfigureAwait(false);

        // Set on the open temporary file, before it is closed and before the status read below, so the permissions are
        // part of the state the digest is recorded against and never land on another file through a reused descriptor.
        if (!_adoptExisting)
        {
            ApplyPermissions(objectId);
        }

        // A file closed after being renamed reports its close-after-write under the new name, which the watcher would take
        // for a local write of the downloaded file and so drop the digest recorded below. Closed now, the event carries the
        // hidden temporary name, which the watcher ignores.
        var written = Linux.Stat(_publication.File);
        _writtenIdentity = LocalIdentity.Compose(written.Inode, Linux.Generation(_publication.File));
        if (!_adoptExisting)
        {
            CloseTemporaryFile();
        }

        return ConfinedRoot.Guarded(objectId, () =>
        {
            using var root = _client.Root.OpenRoot();
            using (_client.Root.OpenParent(root, _parent.RelativePath, _parent.Id))
            {
                // Proves the parent is still reachable at its path as the same directory; the commit uses the handle
                // already held, which refers to that same directory.
            }

            if (_adoptExisting)
            {
                AdoptExisting(root, digest);
            }
            else if (_original is null)
            {
                Record(LocalCommitKind.NewFile, previous: null, digest);
                CommitNewFile();
            }
            else
            {
                CommitRevision(root, _original, digest);
            }

            _publication.FlushDirectory();
            _committed = true;
            EndTemporary();
            using var created = _client.Root.OpenChild(root, _parent, _parent.RelativePath, _name, expectedId: default, expectDirectory: false, ownsParent: false);
            if (!_adoptExisting)
            {
                // The committed file is the temporary one, so the digest read before the rename is its content's, as
                // long as nothing wrote to it since; the rename moved only its status change time.
                if (written.ContentVersion == created.Stat.ContentVersion && Linux.Stat(created.Handle).Inode == written.Inode)
                {
                    _client.Content.Record(created.ObjectId, created.Stat, Linux.Stat(created.Handle), digest);
                }
            }

            return _client.ToInfo(created);
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_content is not null)
        {
            await _content.DisposeAsync().ConfigureAwait(false);
        }

        // Unpublished, the publication removes its temporary file, only while the name still holds it.
        _publication.Dispose();
        if (!_committed)
        {
            EndTemporary();
        }

        _parent.Dispose();
    }

    /// <summary>
    /// Gives the temporary file the permissions it is published with: the replaced file's own for a revision, or those
    /// an ordinary program creating it here would get for a new file.
    /// </summary>
    private void ApplyPermissions(long objectId) =>
        ConfinedRoot.Guarded(objectId, () =>
        {
            if (_original is null)
            {
                _publication.PermitAsNewFile();
                return true;
            }

            using var root = _client.Root.OpenRoot();
            using var current = _client.Root.OpenChild(root, _parent, _parent.RelativePath, _name, _original.Id, expectDirectory: false, ownsParent: false);
            _publication.PermitAs(current.Handle);
            return true;
        });

    private void CommitNewFile()
    {
        try
        {
            _publication.PublishNew(_name);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.DuplicateName, default, "An item with this name appeared while the file was being written", exception);
        }
    }

    /// <summary>
    /// Keeps the held file if the download is identical to it and discards the download; otherwise releases the held file
    /// to the engine, which then treats the two as a name clash and keeps both. A kept file's digest is the download's, and
    /// is recorded when the file did not change while it was compared. Its status is read before it is written back, so a
    /// write landing between the two moves a time or is in the bytes compared, and a later write through a mapping moves
    /// its times.
    /// </summary>
    private void AdoptExisting(VerifiedRoot root, ReadOnlyMemory<byte> digest)
    {
        var relativePath = _parent.RelativePath.Length == 0 ? _name : $"{_parent.RelativePath}/{_name}";
        bool identical;
        using (var existing = _client.Root.OpenChild(root, _parent, _parent.RelativePath, _name, expectedId: default, expectDirectory: false, ownsParent: false))
        {
            var before = Linux.Stat(existing.Handle);
            _client.Content.WaitPastStamp(before);
            Linux.WriteBack(existing.Handle);
            identical = SameContent(existing.Handle, _publication.File);
            if (identical)
            {
                _client.Content.Record(existing.ObjectId, before, Linux.Stat(existing.Handle), digest);
            }
        }

        _client.Adoption.Release(relativePath);
        if (!identical)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.DuplicateName, default, "The local file differs from the Proton Drive version. Both copies were kept");
        }

        _publication.Discard();
    }

    private static bool SameContent(SafeFileHandle first, SafeFileHandle second)
    {
        if (RandomAccess.GetLength(first) != RandomAccess.GetLength(second))
        {
            return false;
        }

        var left = new byte[256 * 1024];
        var right = new byte[256 * 1024];
        for (long offset = 0; ; offset += left.Length)
        {
            var read = RandomAccess.Read(first, left, offset);
            if (read == 0)
            {
                return true;
            }

            if (RandomAccess.Read(second, right.AsSpan(0, read), offset) != read || !left.AsSpan(0, read).SequenceEqual(right.AsSpan(0, read)))
            {
                return false;
            }
        }
    }

    /// <summary>Records the commit about to happen, so a crash before the engine records it can be resolved.</summary>
    private long? Record(LocalCommitKind kind, OriginalFile? previous, ReadOnlyMemory<byte> digest)
    {
        if (_client.CommitLog is not { } log)
        {
            return null;
        }

        var replaced = previous?.ContentVersion;
        return log.Record(new LocalCommit(
            kind,
            _parent.RelativePath,
            _name,
            _writtenIdentity,
            previous?.ObjectId,
            previous is null ? null : _publication.TemporaryName,
            digest.ToArray(),
            replaced is { } size ? (long)size.Size : null,
            replaced is { } time ? (time.ModifiedSeconds * 1_000_000_000) + time.ModifiedNanoseconds : null,
            PreviousSha1: previous is null ? null : _client.Content.Store.Find(previous.ObjectId)?.Sha1,
            ParentIdentity: _parent.Id));
    }

    private void CommitRevision(VerifiedRoot root, OriginalFile original, ReadOnlyMemory<byte> digest)
    {
        using (var current = _client.Root.OpenChild(root, _parent, _parent.RelativePath, _name, original.Id, expectDirectory: false, ownsParent: false))
        {
            if (current.Stat.Version != original.Version)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.MetadataMismatch, original.Id, "The local file changed while the new version was being written");
            }
        }

        var receipt = Record(LocalCommitKind.Revision, original, digest);
        _publication.PublishExchange(_name);

        // The previous object now sits under the temporary name. A write that changed its size or modification time
        // between the check above and the exchange is found here, and the previous object is kept rather than lost. Only
        // those two are compared, because the exchange itself updates the status change time, so a same-size write whose
        // writer puts the modification time back inside that window is not found.
        StatxBuffer previous;
        using (var handle = Linux.OpenAt(_parent.Handle, _publication.TemporaryName, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined))
        {
            previous = Linux.Stat(handle);
        }

        if (_backupRequested || previous.ContentVersion != original.ContentVersion)
        {
            BackupInfo = KeepAsBackup();
            if (receipt is { } number)
            {
                _client.CommitLog!.MovePrevious(number, BackupInfo.Name);
            }
        }
        else if (receipt is { } kept)
        {
            // No system call sets the status change time, so from the clock's next tick on a write shows in it even when its
            // writer puts the modification time back.
            _client.CommitLog!.RecordPreviousChanged(kept, (previous.ChangedSeconds * 1_000_000_000) + previous.ChangedNanoseconds);
        }
        else
        {
            Linux.Unlink(_parent.Handle, _publication.TemporaryName, directory: false);
        }

        // With a receipt, the previous file stays under the hidden temporary name, which the engine ignores, until the
        // receipt is settled; it is what a crash before the engine records the revision is rolled back to.
    }

    private NodeInfo<long> KeepAsBackup()
    {
        var names = new FittedNameFactory<long>(LinuxFileSystemClient.EditConflictNamePattern);
        while (true)
        {
            var backupName = names.GetName(LinuxFileSystemClient.FileNode(_name));
            try
            {
                Linux.Rename(_parent.Handle, _publication.TemporaryName, _parent.Handle, backupName, Linux.RenameNoReplace);
                var path = _parent.RelativePath.Length == 0 ? backupName : $"{_parent.RelativePath}/{backupName}";
                return NodeInfo<long>.File().WithName(backupName).WithPath(path).WithParentId(_parent.Id);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                // The random suffix collided with an existing name; another is drawn.
            }
        }
    }

    /// <summary>Reads the written content's SHA-1, failing the download if it differs from a verified expected digest.</summary>
    private async Task<ReadOnlyMemory<byte>> VerifyChecksumAsync(FileContentChecksum expected, CancellationToken cancellationToken)
    {
        await using var content = new HandleStream(_publication.File, writable: false);
        var actual = await Sha1.OfAsync(content, cancellationToken).ConfigureAwait(false);
        if (expected.Sha1 is { } expectedSha1 && !actual.Span.SequenceEqual(expectedSha1.Span) && expected.Sha1Verified)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.IntegrityFailure, default, "The downloaded file's fingerprint doesn't match");
        }

        return actual;
    }

    /// <summary>Forgets the temporary file's record once the file is committed into place or removed.</summary>
    private void EndTemporary()
    {
        if (_temporaryRecord is { } record)
        {
            _client.CommitLog?.EndTemporary(record);
            _temporaryRecord = null;
        }
    }

    /// <summary>Closes the written temporary file before its commit, with the stream written through it.</summary>
    private void CloseTemporaryFile()
    {
        _content?.Dispose();
        _content = null;
        _publication.Close();
    }
}
