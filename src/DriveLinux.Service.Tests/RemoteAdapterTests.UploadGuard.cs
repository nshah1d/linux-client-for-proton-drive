using DriveLinux.Local;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.Adapters;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The upload guard against the SDK's commit timing, through the composition the driver uses: the remote adapter over a
/// Drive that commits once it has read the whole content, the attempt guard and the commit gate. Each case is judged by
/// the Drive's own record of commits and by the journal, independently of what the upload returned.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private static readonly byte[] Upload = [.. Enumerable.Range(0, 64).Select(index => (byte)index)];

    /// <summary>A root that is no longer verified before the content is written lets nothing commit, and the journal says so.</summary>
    [Fact]
    public async Task UploadWithheldBeforeItsContentCommitsNothing()
    {
        using var composed = new Composed(mayCommit: false);

        var error = await Fails(() => composed.UploadAsync(new MemoryStream(Upload), token: Cancel));

        Assert.Equal(FileSystemErrorCode.Offline, error.ErrorCode);
        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>A root lost while the content is transferred withholds its last bytes, so nothing commits.</summary>
    [Fact]
    public async Task UploadWithheldWhenTheRootIsLostDuringTransferCommitsNothing()
    {
        using var composed = new Composed(mayCommit: true);
        var source = new ChunkedStream(Upload, chunk: 8, afterFirstRead: () => composed.MayCommit = false);

        var error = await Fails(() => composed.UploadAsync(source, token: Cancel));

        Assert.Equal(FileSystemErrorCode.Offline, error.ErrorCode);
        Assert.True(source.Handed > 0 && source.Handed <= Upload.Length);
        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>
    /// An upload Proton committed stays recorded as committed, with its node, when the root is refused afterwards and
    /// the upload is abandoned without being finished.
    /// </summary>
    [Fact]
    public async Task UploadRefusedAfterItsCommitStaysCommitted()
    {
        using var composed = new Composed(mayCommit: true);

        await composed.UploadAsync(new MemoryStream(Upload), finish: false, afterWrite: () => composed.MayCommit = false, token: Cancel);

        var committed = Assert.Single(composed.Drive.Uploads);
        Assert.Equal(AttemptState.Committed, composed.Attempt().State);
        Assert.Equal(committed.NodeUid, Assert.Single(composed.Journal.Attempts.CommitsNotSeenByEngine(Composed.RootId)).ResultId);
    }

    /// <summary>
    /// An upload read from content that cannot seek, as a local file's handle stream is, commits once and is recorded as
    /// committed: the Drive reads the content's length after its commit, as the SDK does for its upload telemetry, and the
    /// guard answers it as the content it wraps does.
    /// </summary>
    [Fact]
    public async Task UploadFromContentThatCannotSeekCommitsAndIsRecorded()
    {
        using var composed = new Composed(mayCommit: true);

        await composed.UploadAsync(new ChunkedStream(Upload, chunk: 8, afterFirstRead: () => { }), token: Cancel);

        Assert.Single(composed.Drive.Uploads);
        Assert.Equal(AttemptState.Committed, composed.Attempt().State);
    }

    /// <summary>An upload whose answer is lost after Proton committed it is uncertain, never recorded as not committed.</summary>
    [Fact]
    public async Task UploadWhoseAnswerIsLostAfterItsCommitIsUncertain()
    {
        using var composed = new Composed(mayCommit: true);
        composed.Drive.LoseUploadAnswers = true;

        await Assert.ThrowsAnyAsync<Exception>(() => composed.UploadAsync(new MemoryStream(Upload), token: Cancel));

        Assert.Single(composed.Drive.Uploads);
        Assert.Equal(AttemptState.Uncertain, composed.Attempt().State);
    }

    /// <summary>An upload cancelled while its content is transferred is uncertain, because the service may already hold it.</summary>
    [Fact]
    public async Task UploadCancelledDuringTransferIsUncertain()
    {
        using var composed = new Composed(mayCommit: true);
        using var cancel = new CancellationTokenSource();
        composed.Drive.WhileReceiving = cancel.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => composed.UploadAsync(new MemoryStream(Upload), token: cancel.Token));

        Assert.Equal(AttemptState.Uncertain, composed.Attempt().State);
    }

    /// <summary>Content too large to hold is streamed, and cancelled partway through its transfer is uncertain too.</summary>
    [Fact]
    public async Task StreamedUploadCancelledDuringTransferIsUncertain()
    {
        using var composed = new Composed(mayCommit: true);
        using var cancel = new CancellationTokenSource();
        // One byte beyond the 128 KiB the commit gate holds in memory, so the content is streamed.
        var large = new byte[(128 * 1024) + 1];
        new Random(3).NextBytes(large);
        var source = new ChunkedStream(large, chunk: 4096, afterFirstRead: cancel.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => composed.UploadAsync(source, checksum: new FileContentChecksum { Sha1 = Sha1.Of(large) }, token: cancel.Token));

        Assert.Equal(AttemptState.Uncertain, composed.Attempt().State);
    }

    /// <summary>
    /// Small content cancelled while it is read into memory, before any of it reaches the drive, sent nothing: the attempt
    /// is not committed, so a retry sends it without a lookup first.
    /// </summary>
    [Fact]
    public async Task SmallUploadCancelledWhileItIsHeldSendsNothing()
    {
        using var composed = new Composed(mayCommit: true);
        using var cancel = new CancellationTokenSource();
        var source = new ChunkedStream(Upload, chunk: 8, afterFirstRead: cancel.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => composed.UploadAsync(source, token: cancel.Token));

        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>
    /// Content whose bytes are not the bytes its digest was taken from is withheld before its last bytes and commits
    /// nothing, even when the Drive compares nothing and the content gives no sign of having changed: the guard's own
    /// digest comparison is what refuses it, and the engine is told to read the file again.
    /// </summary>
    [Fact]
    public async Task UploadWhoseBytesAreNotItsDigestCommitsNothingWhenTheDriveComparesNothing()
    {
        using var composed = new Composed(mayCommit: true);
        composed.Drive.VerifiesDigests = false;
        byte[] torn = [.. Upload];
        torn[^1] ^= 0xFF;
        var source = new ChunkedStream(torn, chunk: 8, afterFirstRead: () => { });

        var error = await Assert.ThrowsAsync<FileRevisionProviderException>(() => composed.UploadAsync(source, token: Cancel));

        Assert.Equal(FileSystemErrorCode.LastWriteTimeTooRecent, error.ErrorCode);
        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>
    /// A local file that reports it changed while it was read is withheld before its last bytes, even when the bytes
    /// read still match the digest, so a change the digest could not see is refused as well.
    /// </summary>
    [Fact]
    public async Task UploadOfAFileThatChangedWhileItWasReadCommitsNothing()
    {
        using var composed = new Composed(mayCommit: true);
        composed.Drive.VerifiesDigests = false;
        ChunkedStream? source = null;
        source = new ChunkedStream(Upload, chunk: 8, afterFirstRead: () => source!.StillAsOpened = false);

        var error = await Assert.ThrowsAsync<FileRevisionProviderException>(() => composed.UploadAsync(source, token: Cancel));

        Assert.Equal(FileSystemErrorCode.LastWriteTimeTooRecent, error.ErrorCode);
        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>Content that carries no digest is withheld before its last bytes and commits nothing, because nothing could verify it.</summary>
    [Fact]
    public async Task UploadWithoutADigestCommitsNothing()
    {
        using var composed = new Composed(mayCommit: true);
        composed.Drive.VerifiesDigests = false;

        var error = await Fails(() => composed.UploadAsync(new MemoryStream(Upload), checksum: FileContentChecksum.Empty, token: Cancel));

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
        Assert.Empty(composed.Drive.Uploads);
        Assert.Equal(AttemptState.NotCommitted, composed.Attempt().State);
    }

    /// <summary>The remote adapter, attempt guard and commit gate over a fake Drive, with a journal of their own.</summary>
    private sealed class Composed : IDisposable
    {
        public const int RootId = 7;

        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pdl-upload-{Guid.NewGuid():N}");
        private readonly DestructiveCommitGate _gate;

        public Composed(bool mayCommit)
        {
            Directory.CreateDirectory(_directory);
            MayCommit = mayCommit;
            Drive = Tree();
            Journal = new OperationJournal(Path.Combine(_directory, "journal.sqlite"));
            var scope = new AttemptScope();
            var guard = new AttemptGuard(new RemoteFileSystemClient(Drive, RootInfo, scope), new DriveInspector(Drive, Root, scope), Journal, RootId, TimeProvider.System);
            _gate = new DestructiveCommitGate(guard, () => true, mayCommitContent: () => MayCommit);
        }

        public FakeDrive Drive { get; }

        public OperationJournal Journal { get; }

        public bool MayCommit { get; set; }

        public Attempt Attempt() => Journal.Attempts.All(RootId).Single();

        public async Task UploadAsync(Stream source, bool finish = true, Action? afterWrite = null, FileContentChecksum? checksum = null, CancellationToken token = default)
        {
            var info = NodeInfo<string>.File().WithParentId("vol~docs").WithName("upload.bin").WithSize(Upload.Length).WithRoot(RootInfo);
            var destination = await _gate.CreateFileAsync(info, null, null!, null!, null, Cancel);
            await using (destination)
            {
                await destination.WriteContentAsync(source, checksum ?? new FileContentChecksum { Sha1 = Sha1.Of(Upload) }, token);
                afterWrite?.Invoke();
                if (finish)
                {
                    await destination.FinishAsync(FileContentChecksum.Empty, Cancel);
                }
            }
        }

        public void Dispose()
        {
            Journal.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>
    /// Content handed over a few bytes at a time, with a hook after the first read. Like a local file's handle stream it
    /// reports its length and position, cannot seek, and says whether its file is still as it was opened.
    /// </summary>
    private sealed class ChunkedStream(byte[] content, int chunk, Action afterFirstRead) : Stream, ISourceContent
    {
        public int Handed { get; private set; }

        public bool StillAsOpened { get; set; } = true;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => content.Length;

        public override long Position
        {
            get => Handed;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(Math.Min(count, chunk), content.Length - Handed);
            Array.Copy(content, Handed, buffer, offset, take);
            var first = Handed == 0;
            Handed += take;
            if (first)
            {
                afterFirstRead();
            }

            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
