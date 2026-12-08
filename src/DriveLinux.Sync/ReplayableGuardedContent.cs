using DriveLinux.Local;

namespace DriveLinux.Sync;

/// <summary>
/// A small upload's content, held in memory and read through the same three checks as <see cref="GuardedContentStream"/>
/// on every pass, so the SDK can rewind it. The SDK sends a small file in one request only when it can rewind the
/// content, because it falls back to the three-step route by reading the content again from its start; streamed content
/// cannot be rewound, so without this every small file would take the three-step route.
/// </summary>
/// <remarks>
/// <para>
/// Each pass is a new <see cref="GuardedContentStream"/> over the held bytes, so the root, the source file and the digest
/// are checked again at the read that completes the content, the one boundary the uploader exposes before its commit, on
/// the fallback's pass as on the first. The source check still asks the file that was opened, never the copy.
/// </para>
/// <para>
/// Only a rewind to the start is accepted, the one seek the uploader makes; any other position would hand over bytes the
/// pass's digest was not taken over. A refusal on any pass stays, so a refused upload is never taken as committed.
/// </para>
/// </remarks>
internal sealed class ReplayableGuardedContent : Stream, IRefusableContent
{
    /// <summary>
    /// The largest content held in memory. The SDK sends a file in one request only when its size with thumbnails, allowed
    /// a tenth more for encryption, stays under 128 KiB, so every file it would send that way is within this bound.
    /// </summary>
    public const long Limit = 128 * 1024;

    private readonly byte[] _bytes;
    private readonly ISourceContent? _source;
    private readonly Func<bool> _mayCommit;
    private readonly ReadOnlyMemory<byte>? _expectedSha1;
    private GuardedContentStream _pass;
    private ContentRefusal _reason;

    private ReplayableGuardedContent(byte[] bytes, ISourceContent? source, Func<bool> mayCommit, ReadOnlyMemory<byte>? expectedSha1)
    {
        _bytes = bytes;
        _source = source;
        _mayCommit = mayCommit;
        _expectedSha1 = expectedSha1;
        _pass = NewPass();
    }

    public bool Refused => Reason != ContentRefusal.None;

    /// <summary>Gets why the content was refused on any pass, or <see cref="ContentRefusal.None"/> when it was not.</summary>
    public ContentRefusal Reason => _reason != ContentRefusal.None ? _reason : _pass.Reason;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _bytes.Length;

    public override long Position
    {
        get => _pass.Position;
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <summary>
    /// Reads a source's content into memory when the source reports at most <see cref="Limit"/> bytes left, or returns null
    /// without reading when it reports more or no length, so the caller streams it. Exactly the reported length is read;
    /// a file that grew or shrank since its digest was taken is refused by the digest check at the completing read, as it
    /// would be streamed.
    /// </summary>
    public static async Task<ReplayableGuardedContent?> TryHoldAsync(Stream source, Func<bool> mayCommit, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken)
    {
        long length;
        try
        {
            length = source.Length - source.Position;
        }
        catch (NotSupportedException)
        {
            return null;
        }

        if (length is < 0 or > Limit)
        {
            return null;
        }

        var bytes = new byte[length];
        var held = 0;
        while (held < bytes.Length)
        {
            var read = await source.ReadAsync(bytes.AsMemory(held), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            held += read;
        }

        // A file that ends early is held as read: the digest check refuses it at the completing read, as it would refuse
        // the same file streamed.
        return new ReplayableGuardedContent(held == bytes.Length ? bytes : bytes[..held], source as ISourceContent, mayCommit, expectedSha1);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return _pass.Read(buffer);
        }
        finally
        {
            Remember();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _pass.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Remember();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Starts a new pass from the start; only that rewind is accepted.</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        if (offset != 0 || origin != SeekOrigin.Begin)
        {
            throw new NotSupportedException("Only a rewind to the start of the content is supported");
        }

        Remember();
        _pass.Dispose();
        _pass = NewPass();
        return 0;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pass.Dispose();
        }

        base.Dispose(disposing);
    }

    private GuardedContentStream NewPass() => new(new HeldSource(_bytes, _source), _mayCommit, _expectedSha1);

    /// <summary>Keeps the first refusal of any pass, so a later pass cannot clear it.</summary>
    private void Remember()
    {
        if (_reason == ContentRefusal.None)
        {
            _reason = _pass.Reason;
        }
    }

    /// <summary>The held bytes as one pass reads them, answering the source check from the file that was opened.</summary>
    private sealed class HeldSource(byte[] bytes, ISourceContent? source) : MemoryStream(bytes, writable: false), ISourceContent
    {
        public bool StillAsOpened => source?.StillAsOpened ?? true;
    }
}
