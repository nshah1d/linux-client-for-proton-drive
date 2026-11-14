using Proton.Cryptography.Pgp;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Encoding and decoding ASCII armour leaves nothing behind. Proton's cryptography hands each output stream to its
/// native library through a handle that keeps the stream alive until it is freed, and the SDK armours and unarmours on
/// every node it reads, so a handle left allocated holds a stream and its buffer for the life of the service. The heap is
/// read for the whole process, so the test runs alone.
/// </summary>
[Collection(nameof(ProcessWideCollections))]
public sealed class ArmourHandleTests
{
    [Fact]
    public void ArmouringAndUnarmouringRetainNothing()
    {
        var message = new byte[4096];
        Random.Shared.NextBytes(message);
        RoundTrip(message, 100);
        var before = Retained();

        RoundTrip(message, 20_000);

        // Twenty thousand round trips of four kilobytes each would hold well over a hundred megabytes were any stream kept.
        Assert.InRange(Retained() - before, long.MinValue, 4L << 20);
    }

    private static void RoundTrip(byte[] message, int times)
    {
        for (var time = 0; time < times; time++)
        {
            var armoured = PgpArmorEncoder.Encode(message, PgpBlockType.Message);
            var decoded = PgpArmorDecoder.Decode(armoured);
            Assert.Equal(message.Length, decoded.Count);
        }
    }

    private static long Retained()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: false);
    }
}
