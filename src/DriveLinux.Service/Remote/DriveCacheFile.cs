using Microsoft.Data.Sqlite;
using Proton.Sdk.Caching;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Opens the Drive cache, which holds nothing that cannot be fetched again. An existing file whose contents do not open
/// as the cache or do not answer a read is set aside under a dated name with any journal files and replaced by an empty
/// cache, so damage costs a refetch and never stops the session. Only the newest damaged file is kept beside it, for a
/// report: earlier ones and their journal files are removed as it is set aside, since each would otherwise stay for the
/// life of the state directory. A failure with the file absent, such as a state directory that cannot be written, is
/// reported as it is. A cache written under another key needs nothing here, because the SDK clears it on the first
/// value it cannot authenticate, and one from another schema version is dropped and recreated by the SDK when it opens.
/// </summary>
internal static class DriveCacheFile
{
    /// <param name="path">The cache's file.</param>
    /// <param name="open">Opens the encrypted cache at a path.</param>
    /// <param name="cancellationToken">Ends the read that proves the opened cache answers.</param>
    /// <returns>The open cache and the path a damaged file was moved to, if one was.</returns>
    public static async Task<(ICacheRepository Cache, string? SetAside)> OpenAsync(string path, Func<string, ICacheRepository> open, CancellationToken cancellationToken)
    {
        ICacheRepository? cache = null;
        try
        {
            cache = open(path);
            await cache.TryGetAsync("drive-linux:probe", cancellationToken).ConfigureAwait(false);
            return (cache, null);
        }
        catch (Exception exception) when (IsDamage(exception) && File.Exists(path))
        {
            if (cache is not null)
            {
                await cache.DisposeAsync().ConfigureAwait(false);
            }

            SqliteConnection.ClearAllPools();
            foreach (var earlier in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".damaged-*"))
            {
                File.Delete(earlier);
            }

            var setAside = $"{path}.damaged-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}";
            File.Move(path, setAside);
            foreach (var suffix in (string[])["-wal", "-shm", "-journal"])
            {
                if (File.Exists(path + suffix))
                {
                    File.Move(path + suffix, setAside + suffix);
                }
            }

            cache = open(path);
            await cache.TryGetAsync("drive-linux:probe", cancellationToken).ConfigureAwait(false);
            return (cache, setAside);
        }
    }

    /// <summary>Failures that come from what the file holds rather than from where it is.</summary>
    private static bool IsDamage(Exception exception) =>
        exception is SqliteException or FormatException or InvalidCastException or OverflowException;
}
