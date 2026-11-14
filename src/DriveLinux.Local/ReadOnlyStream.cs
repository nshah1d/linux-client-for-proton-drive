namespace DriveLinux.Local;

/// <summary>
/// A stream read once from start to end: it cannot seek, be written to or have its position set, and flushing it does
/// nothing, since nothing is ever written. A derived stream supplies its reads, its length, the position it reports and
/// what it disposes; an array read handed over asynchronously goes through its memory read.
/// </summary>
public abstract class ReadOnlyStream : Stream
{
    public sealed override bool CanRead => true;

    public sealed override bool CanSeek => false;

    public sealed override bool CanWrite => false;

    public sealed override long Position
    {
        get => ReadPosition;
        set => throw new NotSupportedException();
    }

    /// <summary>Gets the position the stream reports; a stream that keeps none leaves it unsupported.</summary>
    protected virtual long ReadPosition => throw new NotSupportedException();

    /// <summary>
    /// Reads into memory; every derived stream supplies it, since the array read below forwards to it and
    /// <see cref="Stream"/>'s own memory read would forward back.
    /// </summary>
    public abstract override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    public sealed override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public sealed override void Flush()
    {
    }

    public sealed override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public sealed override void SetLength(long value) => throw new NotSupportedException();

    public sealed override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
