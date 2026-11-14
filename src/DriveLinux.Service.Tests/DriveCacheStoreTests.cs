using System.Security.Cryptography;
using DriveLinux.Service.Sessions;
using Proton.Sdk.Caching;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The Drive cache's file: reading it writes nothing, it holds no more than its limit by evicting what was written longest
/// ago, and it opens a file the SDK's own cache wrote, in the same schema.
/// </summary>
public sealed class DriveCacheStoreTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadingWritesNothing()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        await using var cache = DriveCacheStore.OpenFile(path);
        await cache.EnsureValueFormatVersionAsync("drive-v1", Cancel);
        await cache.SetAsync("node:1", new byte[] { 1, 2, 3 }, Cancel);
        var stored = Stored(path);

        for (var read = 0; read < 200; read++)
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, await cache.TryGetAsync("node:1", Cancel));
        }

        Assert.Equal(stored, Stored(path));
    }

    [Fact]
    public async Task HoldsNoMoreThanItsLimitAndEvictsWhatWasWrittenLongestAgo()
    {
        using var place = new Place();
        await using var cache = DriveCacheStore.OpenFile(Path.Combine(place.Container, "drive-cache.sqlite"));
        await cache.EnsureValueFormatVersionAsync("drive-v1", Cancel);
        for (var index = 0; index < DriveCacheStore.MaxEntries; index++)
        {
            await cache.SetAsync($"node:{index:D5}", new byte[] { 1 }, Cancel);
            await Task.Delay(index % 100 == 0 ? 2 : 0, Cancel);
        }

        // The first key read often still goes first, because reads do not order evictions.
        Assert.NotNull(await cache.TryGetAsync("node:00000", Cancel));
        await Task.Delay(2, Cancel);
        for (var index = DriveCacheStore.MaxEntries; index < DriveCacheStore.MaxEntries * 3; index++)
        {
            await cache.SetAsync($"node:{index:D5}", new byte[] { 2 }, Cancel);
        }

        var held = 0;
        for (var index = 0; index < DriveCacheStore.MaxEntries * 3; index++)
        {
            held += await cache.TryGetAsync($"node:{index:D5}", Cancel) is null ? 0 : 1;
        }

        Assert.InRange(held, 1, DriveCacheStore.MaxEntries);
        Assert.Null(await cache.TryGetAsync("node:00000", Cancel));
        Assert.NotNull(await cache.TryGetAsync($"node:{DriveCacheStore.MaxEntries * 3 - 1:D5}", Cancel));
    }

    [Fact]
    public async Task OpensAFileTheSdksCacheWrote()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        using (var sdk = SqliteCacheRepository.OpenFile(path))
        {
            sdk.EnsureValueFormatVersion("drive-v1");
            sdk.Set("share-key", new byte[] { 7, 7 });
        }

        await using var cache = DriveCacheStore.OpenFile(path);
        await cache.EnsureValueFormatVersionAsync("drive-v1", Cancel);
        Assert.Equal(new byte[] { 7, 7 }, await cache.TryGetAsync("share-key", Cancel));
        await cache.EnsureValueFormatVersionAsync("drive-v2", Cancel);
        Assert.Null(await cache.TryGetAsync("share-key", Cancel));
    }

    /// <summary>The bytes of the database and of its log, together standing for every write that reached storage.</summary>
    private static (string Database, string Log) Stored(string path) =>
        (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), File.Exists(path + "-wal") ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path + "-wal"))) : string.Empty);
}
