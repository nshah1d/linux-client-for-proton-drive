using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// A sequential stream over a file handle it does not own, so a caller disposing the stream leaves the handle open for
/// the revision that still has to verify, commit or discard the file.
/// </summary>
internal sealed class HandleStream(SafeFileHandle handle, bool writable) : Stream
{
    private long _position;

    public override bool CanRead => !writable;

    public override bool CanSeek => false;

    public override bool CanWrite => writable;

    public override long Length => RandomAccess.GetLength(handle);

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        EnsureReadable();
        var read = RandomAccess.Read(handle, buffer, _position);
        _position += read;
        WorkLedger.Count(WorkKind.BytesRead, read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureReadable();
        var read = await RandomAccess.ReadAsync(handle, buffer, _position, cancellationToken).ConfigureAwait(false);
        _position += read;
        WorkLedger.Count(WorkKind.BytesRead, read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureWritable();
        RandomAccess.Write(handle, buffer, _position);
        _position += buffer.Length;
        WorkLedger.Count(WorkKind.BytesWritten, buffer.Length);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureWritable();
        await RandomAccess.WriteAsync(handle, buffer, _position, cancellationToken).ConfigureAwait(false);
        _position += buffer.Length;
        WorkLedger.Count(WorkKind.BytesWritten, buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private void EnsureReadable()
    {
        if (writable)
        {
            throw new NotSupportedException("The stream is write-only.");
        }
    }

    private void EnsureWritable()
    {
        if (!writable)
        {
            throw new NotSupportedException("The stream is read-only.");
        }
    }
}
