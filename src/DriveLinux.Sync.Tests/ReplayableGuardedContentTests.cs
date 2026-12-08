using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.Adapters;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using Sha1 = DriveLinux.Testing.Sha1;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Small upload content the SDK can rewind, so it is sent in one request, read through the gate's checks on every pass;
/// and larger content still streamed.
/// </summary>
public sealed class ReplayableGuardedContentTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Small content can be rewound and read whole again, with the same bytes on each pass.</summary>
    [Fact]
    public async Task SmallContentIsReadWholeOnEveryPass()
    {
        var content = Bytes(5_000);
        await using var held = (await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(content), () => true, Sha1.Of(content), Cancel))!;

        Assert.True(held.CanSeek);
        Assert.Equal(content.Length, held.Length);
        Assert.Equal(content, await ReadAllAsync(held));
        Assert.Equal(0, held.Seek(0, SeekOrigin.Begin));
        Assert.Equal(content, await ReadAllAsync(held));
        Assert.False(held.Refused);
    }

    /// <summary>Content of exactly the limit is held; one byte more, or a source that reports no length, is left to be streamed.</summary>
    [Fact]
    public async Task OnlyContentWithinTheLimitIsHeld()
    {
        var atLimit = Bytes((int)ReplayableGuardedContent.Limit);
        Assert.NotNull(await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(atLimit), () => true, Sha1.Of(atLimit), Cancel));

        var beyond = Bytes((int)ReplayableGuardedContent.Limit + 1);
        var beyondSource = new MemoryStream(beyond);
        Assert.Null(await ReplayableGuardedContent.TryHoldAsync(beyondSource, () => true, Sha1.Of(beyond), Cancel));
        Assert.Equal(0, beyondSource.Position);

        Assert.Null(await ReplayableGuardedContent.TryHoldAsync(new Unmeasured(), () => true, null, Cancel));
    }

    /// <summary>
    /// The root is checked again at the read that completes each pass: a root that stops being verified after the first
    /// pass refuses the second before its last bytes, and the refusal stays after a further rewind.
    /// </summary>
    [Fact]
    public async Task EveryPassChecksTheRootBeforeItsLastBytes()
    {
        var content = Bytes(4_096);
        var verified = true;
        await using var held = (await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(content), () => verified, Sha1.Of(content), Cancel))!;
        Assert.Equal(content, await ReadAllAsync(held));

        verified = false;
        held.Seek(0, SeekOrigin.Begin);
        await Assert.ThrowsAsync<ContentCommitRefusedException>(() => ReadAllAsync(held));
        Assert.Equal(ContentRefusal.Root, held.Reason);

        verified = true;
        held.Seek(0, SeekOrigin.Begin);
        Assert.True(held.Refused);
        Assert.Equal(ContentRefusal.Root, held.Reason);
    }

    /// <summary>Bytes that are not the bytes the digest was taken from, and a source file changed since it was opened, are refused on the pass that reads them.</summary>
    [Fact]
    public async Task EveryPassChecksTheDigestAndTheSourceFile()
    {
        var content = Bytes(2_000);
        await using var wrongDigest = (await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(content), () => true, Sha1.Of(Bytes(2_000, seed: 9)), Cancel))!;
        await Assert.ThrowsAsync<ContentCommitRefusedException>(() => ReadAllAsync(wrongDigest));
        Assert.Equal(ContentRefusal.SourceChanged, wrongDigest.Reason);

        var source = new OpenedFile(content);
        await using var changed = (await ReplayableGuardedContent.TryHoldAsync(source, () => true, Sha1.Of(content), Cancel))!;
        Assert.Equal(content, await ReadAllAsync(changed));
        source.StillAsOpened = false;
        changed.Seek(0, SeekOrigin.Begin);
        await Assert.ThrowsAsync<ContentCommitRefusedException>(() => ReadAllAsync(changed));
        Assert.Equal(ContentRefusal.SourceChanged, changed.Reason);
    }

    /// <summary>
    /// The largest file the SDK sends in one request, 119,156 bytes (with no thumbnails, a tenth more for encryption is
    /// 131,071.6 bytes, under its 131,072), is held, so no file the SDK would send that way is streamed.
    /// </summary>
    [Fact]
    public async Task TheLargestFileTheSdkSendsInOneRequestIsHeld()
    {
        var content = Bytes(119_156);
        Assert.True(content.Length * 1.1 < 128 * 1024);

        await using var held = (await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(content), () => true, Sha1.Of(content), Cancel))!;

        Assert.NotNull(held);
        Assert.True(held.CanSeek);
    }

    /// <summary>A file that ends before the length it reported is held as read, and refused by its digest before its last bytes.</summary>
    [Fact]
    public async Task ContentThatEndsEarlyIsHeldAsReadAndRefused()
    {
        var content = Bytes(1_000);
        await using var held = (await ReplayableGuardedContent.TryHoldAsync(new EndsEarly(content[..600], reported: content.Length), () => true, Sha1.Of(content), Cancel))!;

        Assert.Equal(600, held.Length);
        await Assert.ThrowsAsync<ContentCommitRefusedException>(() => ReadAllAsync(held));
        Assert.Equal(ContentRefusal.SourceChanged, held.Reason);
    }

    /// <summary>Only the rewind to the start the uploader makes is accepted.</summary>
    [Fact]
    public async Task OnlyARewindToTheStartIsAccepted()
    {
        var content = Bytes(100);
        await using var held = (await ReplayableGuardedContent.TryHoldAsync(new MemoryStream(content), () => true, Sha1.Of(content), Cancel))!;

        Assert.Throws<NotSupportedException>(() => { held.Seek(1, SeekOrigin.Begin); });
        Assert.Throws<NotSupportedException>(() => { held.Seek(0, SeekOrigin.End); });
        Assert.Throws<NotSupportedException>(() => { held.Position = 5; });
        held.Position = 0;
        Assert.Equal(content, await ReadAllAsync(held));
    }

    /// <summary>
    /// Through the gate, as the SDK's uploader meets it: a small file's content can be rewound and read again whole, which
    /// the SDK requires before it sends a file in one request; a file over the limit is streamed and cannot be.
    /// </summary>
    [Fact]
    public async Task TheGateHandsTheUploaderRewindableContentOnlyForSmallFiles()
    {
        var small = Bytes(10_000);
        var smallSeen = new RewindingRevision();
        await new GatedRevision(smallSeen, () => true).WriteContentAsync(new MemoryStream(small), new FileContentChecksum { Sha1 = Sha1.Of(small) }, Cancel);
        Assert.True(smallSeen.CouldSeek);
        Assert.Equal([small, small], smallSeen.Passes);

        var large = Bytes((int)ReplayableGuardedContent.Limit + 1);
        var largeSeen = new RewindingRevision();
        await new GatedRevision(largeSeen, () => true).WriteContentAsync(new MemoryStream(large), new FileContentChecksum { Sha1 = Sha1.Of(large) }, Cancel);
        Assert.False(largeSeen.CouldSeek);
        Assert.Equal([large], largeSeen.Passes);
    }

    /// <summary>A small file changed while it was read is withheld through the gate as it is when streamed: as a file written too recently, which the engine reads again.</summary>
    [Fact]
    public async Task TheGateRefusesAChangedSmallFileAsItRefusesAStreamedOne()
    {
        var content = Bytes(3_000);
        var refusal = await Assert.ThrowsAsync<FileRevisionProviderException>(() =>
            new GatedRevision(new RewindingRevision(), () => true).WriteContentAsync(new MemoryStream(content), new FileContentChecksum { Sha1 = Sha1.Of(Bytes(3_000, seed: 7)) }, Cancel));

        Assert.Equal(FileSystemErrorCode.LastWriteTimeTooRecent, refusal.ErrorCode);
    }

    private static byte[] Bytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Cancel);
        return copy.ToArray();
    }

    /// <summary>A source that reports no length, as a pipe does.</summary>
    private sealed class Unmeasured : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A file that reports a longer length than it delivers, as a file truncated after it was measured does.</summary>
    private sealed class EndsEarly(byte[] delivered, long reported) : MemoryStream(delivered, writable: false)
    {
        public override long Length => reported;
    }

    /// <summary>A local file's content whose file can be changed after it was opened.</summary>
    private sealed class OpenedFile(byte[] content) : MemoryStream(content, writable: false), ISourceContent
    {
        public bool StillAsOpened { get; set; } = true;
    }

    /// <summary>
    /// A destination that reads the content the way the SDK's uploader does on the small route: it reads the content whole
    /// and, when it can, rewinds and reads it again, as the fallback to the three-step route does.
    /// </summary>
    private sealed class RewindingRevision : IDestinationRevision<string>
    {
        public bool CouldSeek { get; private set; }

        public List<byte[]> Passes { get; } = [];

        public NodeInfo<string> FileInfo { get; } = NodeInfo<string>.File().WithId("file").WithName("f.bin");

        public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

        public bool ImmediateHydrationRequired => false;

        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException();

        public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            CouldSeek = source.CanSeek;
            Passes.Add(await ReadAllAsync(source));
            if (CouldSeek)
            {
                source.Seek(0, SeekOrigin.Begin);
                Passes.Add(await ReadAllAsync(source));
            }
        }

        public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(FileInfo);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
