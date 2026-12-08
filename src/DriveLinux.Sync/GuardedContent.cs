using System.Security.Cryptography;
using DriveLinux.Local;

namespace DriveLinux.Sync;

/// <summary>Content whose reader may have been refused the rest of it, so the transfer could not have been completed.</summary>
public interface IRefusableContent
{
    /// <summary>Gets whether the content was refused before its last bytes were handed over.</summary>
    bool Refused { get; }

    /// <summary>Gets why the content was refused, or <see cref="ContentRefusal.None"/> when it was not.</summary>
    ContentRefusal Reason { get; }
}

/// <summary>
/// The refusal a guarded content stream raises in place of its last bytes. It derives from
/// <see cref="InvalidOperationException"/> because the SDK's uploader treats that as an error it does not resume, so the
/// transfer ends at once rather than reading the refused content again.
/// </summary>
public sealed class ContentCommitRefusedException : InvalidOperationException
{
    public ContentCommitRefusedException()
        : base("The local drive could no longer be verified. The transfer was stopped and no upload was completed")
    {
    }

    public ContentCommitRefusedException(string message)
        : base(message)
    {
    }

    public ContentCommitRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Why a guarded upload's content was refused before its last bytes were handed over.</summary>
public enum ContentRefusal
{
    /// <summary>The content was not refused.</summary>
    None,

    /// <summary>The root is no longer the registered storage on the mount the content was read from.</summary>
    Root,

    /// <summary>The local file changed while it was read, or the bytes read are not the bytes its digest was taken from.</summary>
    SourceChanged,

    /// <summary>The upload carries no digest of its content, so what was read cannot be verified.</summary>
    NoDigest,
}

/// <summary>
/// An upload's content, read through three checks: that the root is still the registered storage on the mount the
/// content is read from; for a local file's content, that the file still holds what was opened for the read; and that
/// the bytes read are exactly the bytes the upload's digest was taken from. The first two run before the bytes that
/// complete the content are handed over, before an end of content is reported, and after every
/// <see cref="CheckEvery"/> bytes; the digest is compared before the completing bytes are handed over. When any fails,
/// those bytes are withheld and the read throws.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's uploader commits a revision only after it has read and hashed the whole content, so content cut short
/// before its last bytes cannot have been committed. Placing the checks in the reads puts them at the one boundary the
/// unmodified uploader exposes before its commit; a check when the upload is finished would come after the commit.
/// </para>
/// <para>
/// The checks during the transfer only stop a doomed upload early. The checks before the last bytes are the ones that
/// decide, because whatever happened to the storage or the file earlier, the content is complete only if it still holds
/// then.
/// </para>
/// <para>
/// A file changed while it is read would otherwise be sent as a mixture of the bytes before and after the change, under
/// the digest taken before it. The file's status shows most changes at once, but its times can come from a clock that
/// advances in ticks, so whether a write of the same size soon after the file was opened moves them depends on the
/// kernel and the filesystem. The digest comparison does not depend on them: every byte handed over is hashed, and
/// content whose hash is not the digest the engine took when it opened the file is withheld, whatever the remote does.
/// Proton's uploader makes the same comparison, and this one does not rely on it.
/// </para>
/// <para>
/// Content with no digest is refused rather than sent unverified. The commit gate always asks the engine for the digest,
/// so an upload without one means a path that skipped it, and nothing would then stand between a torn read and a commit.
/// </para>
/// <para>
/// The stream reports the length the stream it wraps reports, whether or not that one can seek: the uploader reads the
/// length once its commit has succeeded, so a length this stream could not give would turn a committed upload into a
/// failure the engine then retries under another name.
/// </para>
/// </remarks>
internal sealed class GuardedContentStream(Stream inner, Func<bool> mayCommit, ReadOnlyMemory<byte>? expectedSha1) : ReadOnlyStream, IRefusableContent
{
    /// <summary>How many bytes are handed over between checks during a long transfer.</summary>
    public const long CheckEvery = 64L << 20;

    private readonly long? _length = Remaining(inner);
    private readonly ISourceContent? _source = inner as ISourceContent;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    private long _handed;
    private long _sinceCheck;

    public bool Refused => Reason != ContentRefusal.None;

    /// <summary>Gets why the content was refused, or <see cref="ContentRefusal.None"/> when it was not.</summary>
    public ContentRefusal Reason { get; private set; }

    public override long Length => inner.Length;

    protected override long ReadPosition => _handed;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = Refused ? throw Refusal() : inner.Read(buffer);
        return Hand(buffer[..read]);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = Refused ? throw Refusal() : await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Hand(buffer.Span[..read]);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }

    private ContentCommitRefusedException Refusal() => Reason switch
    {
        ContentRefusal.SourceChanged => new ContentCommitRefusedException("The local file changed while it was being read. The transfer was stopped and no upload was completed"),
        ContentRefusal.NoDigest => new ContentCommitRefusedException("The upload has no file fingerprint to check. No upload was completed"),
        _ => new ContentCommitRefusedException(),
    };

    /// <summary>The bytes left to read in a stream that reports its length and position, or null when it reports neither.</summary>
    private static long? Remaining(Stream stream)
    {
        try
        {
            return stream.Length - stream.Position;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Hashes the bytes just read; checks the root and the source where the read completes the content, reports its end,
    /// or crosses the interval, and the digest where it completes the content; then counts the bytes handed over.
    /// </summary>
    private int Hand(ReadOnlySpan<byte> read)
    {
        _hash.AppendData(read);
        WorkLedger.Count(WorkKind.BytesHashed, read.Length);
        _sinceCheck += read.Length;
        var completes = read.Length == 0 || (_length is { } length && _handed + read.Length >= length);
        if (completes || _sinceCheck >= CheckEvery)
        {
            Check(!mayCommit(), ContentRefusal.Root);
            Check(_source is { StillAsOpened: false }, ContentRefusal.SourceChanged);
        }

        if (completes)
        {
            Check(expectedSha1 is null, ContentRefusal.NoDigest);
            Check(!_hash.GetCurrentHash().AsSpan().SequenceEqual(expectedSha1!.Value.Span), ContentRefusal.SourceChanged);
        }

        if (_sinceCheck >= CheckEvery)
        {
            _sinceCheck = 0;
        }

        _handed += read.Length;
        WorkLedger.Count(WorkKind.BytesUploaded, read.Length);
        return read.Length;
    }

    private void Check(bool refused, ContentRefusal reason)
    {
        if (refused)
        {
            Reason = reason;
            throw Refusal();
        }
    }
}
