using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using DriveLinux.Service.Control;
using DriveLinux.Service.Remote;
using DriveLinux.Service.Sessions;
using Proton.Sdk.Caching;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// A root's remote folder is found, or its path created, only through folders this account can prove: a file holding a
/// name, a folder in Trash, a folder whose signatures do not verify, a name held twice and a folder answered as its own
/// parent are refused, and a shared folder is used only when it is one live, verified folder. The Drive cache the
/// commands open is set aside and rebuilt when it cannot be read.
/// </summary>
public sealed class RemoteFolderTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// A folder shared with this account is found by name among the shares and used only when
    /// it is exactly one live folder whose signatures verify; nothing is ever created, and a share no longer listed is
    /// reported absent rather than refused.
    /// </summary>
    [Fact]
    public async Task SharedFolderIsUsedOnlyWhenItIsOneVerifiedLiveFolder()
    {
        var terminal = new RecordingTerminal();
        static RemoteEntry Share(string uid, string name, bool folder = true, bool trashed = false, bool verified = true) => new(uid, name, folder, trashed, verified);

        var drive = new FakeDrive();
        drive.Shared.Add(Share("other", "Other"));
        drive.Shared.Add(Share("shared", "Team"));
        var found = await RemoteFolder.FindSharedAsync(drive, "Team", terminal, Cancel);
        Assert.Equal(("shared", (int?)null), (found.Folder?.Uid, found.Exit));

        var absent = await RemoteFolder.FindSharedAsync(new FakeDrive(), "Team", terminal, Cancel);
        Assert.Equal((null, (int?)null), (absent.Folder, absent.Exit));

        foreach (var refused in new[]
        {
            new[] { Share("f", "Team", folder: false) },
            [Share("t", "Team", trashed: true)],
            [Share("u", "Team", verified: false)],
            [Share("a", "Team"), Share("b", "Team")],
        })
        {
            var many = new FakeDrive();
            many.Shared.AddRange(refused);
            var result = await RemoteFolder.FindSharedAsync(many, "Team", terminal, Cancel);
            Assert.Equal((null, Protocol.ExitCode(ResultClass.Refused)), (result.Folder, result.Exit));
            Assert.Empty(many.Created);
        }
    }

    /// <summary>
    /// The shares listing marks a name usable exactly where the lookup an addition uses would accept it, and gives each
    /// refused name its reason, an undecryptable name included.
    /// </summary>
    [Fact]
    public async Task TheSharesListingAgreesWithTheLookup()
    {
        var terminal = new RecordingTerminal();
        var drive = new FakeDrive();
        drive.Shared.AddRange(
        [
            new("ok", "Usable", IsFolder: true, IsTrashed: false, AuthorshipVerified: true),
            new("f", "AFile", IsFolder: false, IsTrashed: false, AuthorshipVerified: true),
            new("t", "Trashed", IsFolder: true, IsTrashed: true, AuthorshipVerified: true),
            new("u", "Unverified", IsFolder: true, IsTrashed: false, AuthorshipVerified: false),
            new("a", "Twice", IsFolder: true, IsTrashed: false, AuthorshipVerified: true),
            new("b", "Twice", IsFolder: true, IsTrashed: false, AuthorshipVerified: true),
            new("x", null, IsFolder: true, IsTrashed: false, AuthorshipVerified: true),
        ]);

        var listing = RemoteFolder.Shares(drive.Shared);

        Assert.Equal([null, "AFile", "Trashed", "Twice", "Unverified", "Usable"], listing.Select(share => share.Name).Order(StringComparer.Ordinal));
        Assert.All(listing.Where(share => !share.Usable), share => Assert.NotNull(share.Reason));
        foreach (var share in listing.Where(share => share.Name is not null))
        {
            var found = await RemoteFolder.FindSharedAsync(drive, share.Name!, terminal, Cancel);
            Assert.Equal(share.Usable, found.Folder is not null);
        }
    }

    /// <summary>
    /// A damaged cache file is set aside and replaced by a working empty cache, with no journal file left at the cache's
    /// path for the new database to replay; SQLite itself removes a stray write-ahead log when the damaged file fails to open.
    /// </summary>
    [Fact]
    public async Task DamagedDriveCacheIsSetAsideAndReplaced()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(4096), Cancel);
        await File.WriteAllBytesAsync(path + "-wal", RandomNumberGenerator.GetBytes(64), Cancel);
        var key = RandomNumberGenerator.GetBytes(32);

        var (cache, setAside) = await DriveCacheFile.OpenAsync(path, at => Open(at, key), Cancel);
        await using (cache)
        {
            Assert.NotNull(setAside);
            Assert.True(File.Exists(setAside));
            Assert.Equal(4096, new FileInfo(setAside).Length);
            Assert.False(File.Exists(path + "-journal"));
            await cache.SetAsync("k", new byte[] { 1, 2, 3 }, Cancel);
            Assert.Equal(new byte[] { 1, 2, 3 }, await cache.TryGetAsync("k", Cancel));
        }
    }

    /// <summary>
    /// A cache damaged again replaces the copy set aside before it, journal files included, so only the newest damaged
    /// copy is ever kept; nothing else in the directory is touched.
    /// </summary>
    [Fact]
    public async Task OnlyTheNewestDamagedCacheIsKept()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        var earlier = path + ".damaged-20261001T000000000Z";
        await File.WriteAllBytesAsync(earlier, [1], Cancel);
        await File.WriteAllBytesAsync(earlier + "-wal", [2], Cancel);
        await File.WriteAllBytesAsync(Path.Combine(place.Container, "other.sqlite"), [3], Cancel);
        await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(4096), Cancel);

        var (cache, setAside) = await DriveCacheFile.OpenAsync(path, at => Open(at, RandomNumberGenerator.GetBytes(32)), Cancel);
        await using (cache)
        {
            Assert.Equal([Path.GetFileName(setAside!)], Directory.EnumerateFiles(place.Container, "drive-cache.sqlite.damaged-*").Select(path => Path.GetFileName(path)!).ToArray());
            Assert.True(File.Exists(Path.Combine(place.Container, "other.sqlite")));
        }
    }

    /// <summary>A healthy cache reopens with its entries, and one written under another key reads as empty without being set aside.</summary>
    [Fact]
    public async Task HealthyCacheReopensAndForeignKeyReadsAsEmpty()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        var key = RandomNumberGenerator.GetBytes(32);
        var (first, _) = await DriveCacheFile.OpenAsync(path, at => Open(at, key), Cancel);
        await using (first)
        {
            await first.SetAsync("k", new byte[] { 7 }, Cancel);
        }

        var (same, sameSetAside) = await DriveCacheFile.OpenAsync(path, at => Open(at, key), Cancel);
        await using (same)
        {
            Assert.Null(sameSetAside);
            Assert.Equal(new byte[] { 7 }, await same.TryGetAsync("k", Cancel));
        }

        var (foreign, foreignSetAside) = await DriveCacheFile.OpenAsync(path, at => Open(at, RandomNumberGenerator.GetBytes(32)), Cancel);
        await using (foreign)
        {
            Assert.Null(foreignSetAside);
            Assert.Null(await foreign.TryGetAsync("k", Cancel));
        }
    }

    /// <summary>A valid database whose cache version is not a number is treated as damage, set aside and replaced.</summary>
    [Fact]
    public async Task CacheWithAnUnreadableVersionIsSetAside()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "drive-cache.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source=\"{path}\";Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE CacheVersion (DatabaseSchemaVersion TEXT); INSERT INTO CacheVersion VALUES ('not a number');";
            command.ExecuteNonQuery();
        }

        var (cache, setAside) = await DriveCacheFile.OpenAsync(path, at => Open(at, RandomNumberGenerator.GetBytes(32)), Cancel);
        await using (cache)
        {
            Assert.NotNull(setAside);
            await cache.SetAsync("k", new byte[] { 9 }, Cancel);
            Assert.Equal(new byte[] { 9 }, await cache.TryGetAsync("k", Cancel));
        }
    }

    /// <summary>A cache that cannot be opened because its directory does not exist is reported as it is, and nothing is moved.</summary>
    [Fact]
    public async Task UnopenableLocationIsReportedAndNothingMoved()
    {
        using var place = new Place();
        var path = Path.Combine(place.Container, "missing", "drive-cache.sqlite");

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => DriveCacheFile.OpenAsync(path, at => Open(at, RandomNumberGenerator.GetBytes(32)), Cancel));
        Assert.Empty(Directory.EnumerateFileSystemEntries(place.Container));
    }

    /// <summary>
    /// A path is found when every segment is one live verified folder, and where it runs past the folders that exist the
    /// lookup answers the deepest folder reached and the names still to create, reading only and creating nothing.
    /// </summary>
    [Fact]
    public async Task APathIsFoundOrAnsweredAsTheFoldersToCreate()
    {
        var vault = new RemoteEntry("vault", "Vault", IsFolder: true, IsTrashed: false, AuthorshipVerified: true);
        var drive = new FakeDrive(vault, Other("Elsewhere"));
        drive.Children["vault"] = [new RemoteEntry("notes", "Notes", IsFolder: true, IsTrashed: false, AuthorshipVerified: true)];

        var found = await RemoteFolder.LookUpAsync(drive, "Vault/Notes", Cancel);
        var deeper = await RemoteFolder.LookUpAsync(drive, "Vault/Notes/Daily/Today", Cancel);
        var top = await RemoteFolder.LookUpAsync(drive, "Obsidian", Cancel);

        Assert.Equal(("notes", (string?)null, 0, (string?)null), (found.Folder?.Uid, found.Under, found.Missing.Count, found.Refusal));
        Assert.Equal((null, "notes"), (deeper.Folder, deeper.Under));
        Assert.Equal(["Daily", "Today"], deeper.Missing);
        Assert.Equal((null, FakeDrive.MyFilesUid), (top.Folder, top.Under));
        Assert.Equal(["Obsidian"], top.Missing);
        Assert.Empty(drive.Created);
    }

    /// <summary>
    /// A path whose name is held by a file, a folder in Trash, an unverified folder or two objects is refused with the
    /// reason, and so is an empty segment, `.` or `..`, so nothing is created beside an object the account cannot use.
    /// </summary>
    [Theory]
    [InlineData(false, false, true, 1, "is a file. Choose a folder")]
    [InlineData(true, true, true, 1, "is in Trash")]
    [InlineData(true, false, false, 1, "Couldn't verify")]
    [InlineData(true, false, true, 2, "More than one item is named")]
    public async Task APathHeldByWhatCannotBeUsedIsRefused(bool isFolder, bool isTrashed, bool verified, int count, string reason)
    {
        var holders = Enumerable.Range(0, count).Select(index => new RemoteEntry($"held-{index}", "Vault", isFolder, isTrashed, verified)).ToArray();
        var drive = new FakeDrive(holders);

        var lookup = await RemoteFolder.LookUpAsync(drive, "Vault/Notes", Cancel);
        var malformed = await Task.WhenAll(MalformedPaths.Select(path => RemoteFolder.LookUpAsync(drive, path, Cancel)));

        Assert.Contains(reason, lookup.Refusal, StringComparison.Ordinal);
        Assert.Equal((null, null, 0), (lookup.Folder, lookup.Under, lookup.Missing.Count));
        Assert.All(malformed, refused => Assert.NotNull(refused.Refusal));
    }

    /// <summary>
    /// Creating a path makes each folder inside the one before and answers the last; run again after a lost answer it
    /// finds the folders made and creates nothing more, and a name held by a file stops it.
    /// </summary>
    [Fact]
    public async Task APathIsCreatedOnceInsideTheFolderItReaches()
    {
        var drive = new FakeDrive(Other("Elsewhere"));

        var made = await RemoteFolder.CreatePathAsync(drive, FakeDrive.MyFilesUid, ["Vault", "Notes"], Cancel);
        var again = await RemoteFolder.CreatePathAsync(drive, FakeDrive.MyFilesUid, ["Vault", "Notes"], Cancel);
        drive.Children[made] = [new RemoteEntry("file", "Daily", IsFolder: false, IsTrashed: false, AuthorshipVerified: true)];

        Assert.Equal([(FakeDrive.MyFilesUid, "Vault"), ("created-1", "Notes")], drive.Created);
        Assert.Equal(("created-2", "created-2"), (made, again));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteFolder.CreatePathAsync(drive, made, ["Daily"], Cancel));
        Assert.Equal(2, drive.Created.Count);
    }

    /// <summary>
    /// A root to add named as my_files resolves to My files' own identity with nothing to create, while an empty remote
    /// path is still refused rather than read as My files, and neither creates anything.
    /// </summary>
    [Fact]
    public async Task MyFilesResolvesToItsIdentityAndAnEmptyPathIsStillRefused()
    {
        var drive = new FakeDrive(Other("Vault"));
        var terminal = new RecordingTerminal();

        var myFiles = await Serve.ResolveAsync(drive, new System.Text.Json.Nodes.JsonObject { ["my_files"] = true }, terminal, Cancel);
        var empty = await Serve.ResolveAsync(drive, new System.Text.Json.Nodes.JsonObject { ["remote_path"] = "" }, terminal, Cancel);
        var vault = await Serve.ResolveAsync(drive, new System.Text.Json.Nodes.JsonObject { ["remote_path"] = "Vault" }, terminal, Cancel);

        Assert.Equal(FakeDrive.MyFilesUid, myFiles.RemoteRootId);
        Assert.Equal((null, 0, null), (myFiles.Under, myFiles.Create.Count, myFiles.Refusal));
        Assert.Equal((null, null), (empty.RemoteRootId, empty.Under));
        Assert.NotNull(empty.Refusal);
        Assert.Equal("other-Vault", vault.RemoteRootId);
        Assert.Empty(drive.Created);
    }

    /// <summary>A segment below the first is held to the same refusals as the first.</summary>
    [Theory]
    [InlineData(false, false, "Couldn't verify the name or encryption key")]
    [InlineData(true, true, "as its own parent folder")]
    public async Task ANestedSegmentOfAPathIsHeldToEveryRefusal(bool verified, bool ownIdentity, string reason)
    {
        var vault = new RemoteEntry("vault", "Vault", IsFolder: true, IsTrashed: false, AuthorshipVerified: true);
        var drive = new FakeDrive(vault);
        var nested = ownIdentity ? "vault" : "notes";
        drive.Children["vault"] = [new RemoteEntry(nested, "Notes", IsFolder: true, IsTrashed: false, AuthorshipVerified: verified)];

        var lookup = await RemoteFolder.LookUpAsync(drive, "Vault/Notes", Cancel);

        Assert.Contains(reason, lookup.Refusal, StringComparison.Ordinal);
        Assert.Null(lookup.Folder);
    }

    /// <summary>
    /// A create Proton refuses because the name is taken, with no usable folder of that name to be found afterwards,
    /// stops the walk rather than adopting whatever holds the name.
    /// </summary>
    [Fact]
    public async Task APathWhoseNameIsTakenOutOfSightStopsTheWalk()
    {
        var drive = new FakeDrive(Other("Elsewhere")) { NameTaken = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteFolder.CreatePathAsync(drive, FakeDrive.MyFilesUid, ["Vault"], Cancel));

        Assert.Empty(drive.Created);
    }

    private static readonly string[] MalformedPaths = ["Vault//Notes", "./Vault", "Vault/.."];

    private static EncryptedCacheRepository Open(string path, byte[] key) => new(SqliteCacheRepository.OpenFile(path), key);

    private static RemoteEntry Other(string name) => new($"other-{name}", name, IsFolder: true, IsTrashed: false, AuthorshipVerified: true);

    private sealed class RecordingTerminal : ITerminal
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string text) => Lines.Add(text);
    }

    /// <summary>My files with the given direct children; a created folder joins them, so a second look finds it.</summary>
    private sealed class FakeDrive(params RemoteEntry[] topLevel) : IRemoteDrive
    {
        public const string MyFilesUid = "my-files";

        public Dictionary<string, List<RemoteEntry>> Children { get; } = new() { [MyFilesUid] = [.. topLevel] };

        public List<RemoteEntry> Shared { get; } = [];

        public List<(string Parent, string Name)> Created { get; } = [];

        public bool NameTaken { get; init; }

        public Task<RemoteEntry> MyFilesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteEntry(MyFilesUid, "My files", IsFolder: true, IsTrashed: false, AuthorshipVerified: true));

        public async IAsyncEnumerable<RemoteEntry> ChildrenAsync(string folderUid, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var child in Children.GetValueOrDefault(folderUid) ?? [])
            {
                yield return child;
            }
        }

        public Task<RemoteEntry> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken)
        {
            if (NameTaken)
            {
                throw new RemoteNameTakenException($"The parent already holds an object named {name}");
            }

            Created.Add((parentUid, name));
            var folder = new RemoteEntry($"created-{Created.Count}", name, IsFolder: true, IsTrashed: false, AuthorshipVerified: true);
            if (!Children.TryGetValue(parentUid, out var siblings))
            {
                siblings = [];
                Children[parentUid] = siblings;
            }

            siblings.Add(folder);
            return Task.FromResult(folder);
        }

        public async IAsyncEnumerable<RemoteEntry> SharedWithMeAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var shared in Shared)
            {
                yield return shared;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
