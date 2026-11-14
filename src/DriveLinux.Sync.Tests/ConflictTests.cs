using System.Text;
using Microsoft.Data.Sqlite;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Conflicts through the driver: competing edits, a local edit racing a web deletion, renames racing edits and renames,
/// a local change landing during a download, a conflict across a restart or a crash before the engine records it, a
/// journal from before conflicts named both versions, and conflict names that are already taken, differ only by case or
/// normalisation, or come near the length limit. Every case that drives both trees must end with them equal, every
/// version either side wrote still present on both or kept in the recovery area, and no copy beyond the conflict that
/// explains it.
/// </summary>
public sealed class ConflictTests
{
    /// <summary>
    /// A local edit and a web edit of one file keep both versions on both sides, the local one as an
    /// edit-conflict sibling, and one conflict is recorded for it; keeping both closes it and changes nothing.
    /// </summary>
    [Fact]
    public async Task SimultaneousEditsKeepBothVersionsAndRecordOneConflict()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var remoteId = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "a.txt")!.Id;

        world.Write("r", "a.txt", Content("a-local", 2));
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await SettleAsync(world);

        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("a-local", 2), Content("a-web", 2));
        var sibling = Assert.Single(Directory.GetFiles(world.RootPath("r"), "a (# Edit conflict *C #).txt"));
        Assert.Equal(Content("a-local", 2), await File.ReadAllBytesAsync(sibling, Cancel));
        Assert.Equal(Content("a-web", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "a.txt"), Cancel));

        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", Path.GetFileName(sibling)));
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal((LocalCommitReceipts.EditConflictKind, "a.txt", Path.GetFileName(sibling), remoteId), (conflict.Kind, conflict.OriginalPath, conflict.RecoveryPath, conflict.RemoteNodeId));
        Assert.Equal(await LocalIdOfAsync(world, root, Path.GetFileName(sibling)), conflict.LocalIdentity);
        Assert.Equal((Sha1Hex(Content("a-local", 2)), Sha1Hex(Content("a-web", 2))), (conflict.LocalSha1, conflict.RemoteSha1));
        Assert.Equal([ConflictActions.KeepBoth], conflict.Actions);

        var before = world.LocalSnapshot("r");
        var restore = world.Driver.Admit("resolve_conflict", root.Id, "restore-1", Resolution(root, conflict.Id, "restore"), "test", expectedGeneration: null);
        Assert.Equal(OperationState.Failed, restore.State);
        Assert.StartsWith("invalid_arguments", restore.Result, StringComparison.Ordinal);
        Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id));

        var kept = world.Driver.Admit("resolve_conflict", root.Id, "keep-1", Resolution(root, conflict.Id, "keep_both"), "test", expectedGeneration: null);
        Assert.Equal(OperationState.Completed, kept.State);
        await SettleAsync(world);
        Assert.Empty(world.Driver.Journal.Conflicts.Open(root.Id));
        Assert.Equal(before, world.LocalSnapshot("r"));
        Assert.Empty(world.RemoteEffects(root));
    }

    /// <summary>
    /// A local edit racing a web deletion records a conflict naming the deleted file's own remote object, the local object's
    /// identity, the SHA-1 of both versions and the operations that decide it; an action it does not list
    /// is refused.
    /// </summary>
    [Fact]
    public async Task WebDeletionConflictNamesBothVersionsAndItsActions()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("d/a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var tree = world.RemoteTree(root);
        var remoteId = tree.FindPath(tree.Root, "d/a.txt")!.Id;

        world.Write("r", "d/a.txt", Content("a-local", 2));
        var localId = await LocalIdOfAsync(world, root, "d/a.txt");
        world.WebDelete(root, "d");
        await SettleAsync(world);

        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal((DeletionGuard.ConflictKind, "d/a.txt", remoteId, localId), (conflict.Kind, conflict.OriginalPath, conflict.RemoteNodeId, conflict.LocalIdentity));
        Assert.Equal((Sha1Hex(Content("a-local", 2)), Sha1Hex(Content("a", 1))), (conflict.LocalSha1, conflict.RemoteSha1));
        Assert.Equal([ConflictActions.Restore, ConflictActions.Export, ConflictActions.Discard], conflict.Actions);

        var keep = world.Driver.Admit("resolve_conflict", root.Id, "keep-1", Resolution(root, conflict.Id, "keep_both"), "test", expectedGeneration: null);
        Assert.Equal(OperationState.Failed, keep.State);
        Assert.Contains(ConflictActions.Restore, keep.Result, StringComparison.Ordinal);
        Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id));
    }

    /// <summary>A journal written before conflicts named both versions opens, its open conflicts read with the new fields empty.</summary>
    [Fact]
    public void ConflictRecordedBeforeVersionsWereKeptStillReads()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "journals", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "journal.sqlite");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE conflicts (id INTEGER PRIMARY KEY, root_id INTEGER NOT NULL, kind TEXT NOT NULL, original_path TEXT NOT NULL,
                        recovery_path TEXT NOT NULL, remote_node_id TEXT NOT NULL, recorded_at TEXT NOT NULL, decided INTEGER NOT NULL DEFAULT 0, decision TEXT);
                    INSERT INTO conflicts (root_id, kind, original_path, recovery_path, remote_node_id, recorded_at)
                    VALUES (1, 'web-deletion', 'a.txt', '.ProtonDriveLinux/Recovery/e1/a.txt', 'link-1', '2026-10-14T00:00:00.0000000+00:00');
                    """;
                command.ExecuteNonQuery();
            }

            using var journal = new OperationJournal(path);
            var conflict = Assert.Single(journal.Conflicts.Open(1));
            Assert.Equal(("a.txt", "link-1"), (conflict.OriginalPath, conflict.RemoteNodeId));
            Assert.Null(conflict.LocalIdentity);
            Assert.Null(conflict.LocalSha1);
            Assert.Empty(conflict.Actions);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>An edit conflict recorded before a restart is still open after it, and recorded once.</summary>
    [Fact]
    public async Task EditConflictSurvivesARestartRecordedOnce()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));

        world.Write("r", "a.txt", Content("a-local", 2));
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await SettleAsync(world);
        await world.RestartDriverAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
    }

    /// <summary>
    /// A crash after the revision is committed with its sibling, before the engine records it, rolls
    /// the revision back at start; the engine downloads it again and exactly one conflict is recorded, naming a sibling
    /// that exists and holds the local edit.
    /// </summary>
    [Fact]
    public async Task EditConflictCrashedBeforeTheEngineRecordedItIsRecordedOnce()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));

        world.Write("r", "a.txt", Content("a-local", 2));
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        world.CrashWhen = point => point == "local:create-revision:after:a.txt";
        await world.PassAsync();
        Assert.True(world.CrashedState is not null, $"the pass never reached the revision's commit; it reached {string.Join(", ", world.Points.Distinct())}");
        await world.RestartAfterCrashAsync();
        await SettleAsync(world);

        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("a-local", 2), Content("a-web", 2));
        var conflict = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id));
        Assert.Equal(Content("a-local", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), conflict.RecoveryPath), Cancel));
    }

    /// <summary>
    /// A local rename racing a web edit keeps one object under the local name with the web's bytes,
    /// the same remote identity throughout, and no copy.
    /// </summary>
    [Fact]
    public async Task LocalRenameRacingAWebEditKeepsOneObjectWithTheEdit()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var remoteId = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "a.txt")!.Id;

        File.Move(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(["b.txt", "kept.txt"], world.LocalSnapshot("r").Keys);
        Assert.Equal(Content("a-web", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "b.txt"), Cancel));
        Assert.Equal(remoteId, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "b.txt")!.Id);
        Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
    }

    /// <summary>
    /// A local rename racing a web rename of the same file ends as one object under one of the two
    /// names on both sides, with its identity and bytes unchanged, and nothing duplicated.
    /// </summary>
    [Fact]
    public async Task LocalRenameRacingAWebRenameEndsAsOneObject()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var remoteId = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "a.txt")!.Id;

        File.Move(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        world.WebRename(root, "a.txt", "c.txt");
        await SettleAsync(world);

        AssertSettled(world, root);
        var name = Assert.Single(world.LocalSnapshot("r").Keys, path => path != "kept.txt");
        Assert.True(name is "b.txt" or "c.txt", name);
        Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), name), Cancel));
        Assert.Equal(remoteId, world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, name)!.Id);
    }

    /// <summary>
    /// A local rename and edit racing a web edit keep both versions, each recoverable on both sides.
    /// </summary>
    [Fact]
    public async Task LocalRenameAndEditRacingAWebEditKeepBothVersions()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));

        File.Move(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        world.Write("r", "b.txt", Content("b-local", 2));
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await SettleAsync(world);

        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("b-local", 2), Content("a-web", 2));
    }

    /// <summary>
    /// A local edit landing while a web revision is being downloaded, after the content arrived and
    /// before it replaces the file, is kept on both sides beside the web's revision.
    /// </summary>
    [Fact]
    public async Task LocalEditDuringADownloadIsKept()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var written = false;
        world.CrashWhen = point =>
        {
            if (!written && point == "local:create-revision:before:a.txt")
            {
                written = true;
                File.WriteAllBytes(Path.Combine(world.RootPath("r"), "a.txt"), Content("a-local", 2));
            }

            return false;
        };

        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await SettleAsync(world, passes: 4);

        Assert.True(written);
        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("a-local", 2), Content("a-web", 2));
    }

    /// <summary>
    /// A local file created at a name while the web's file of that name is being downloaded is kept
    /// on both sides beside the downloaded one.
    /// </summary>
    [Fact]
    public async Task LocalFileCreatedDuringADownloadOfItsNameIsKept()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        var written = false;
        world.CrashWhen = point =>
        {
            if (!written && point == "local:create-file:before:n.txt")
            {
                written = true;
                File.WriteAllBytes(Path.Combine(world.RootPath("r"), "n.txt"), Content("n-local", 1));
            }

            return false;
        };

        world.WebAdd(root, "n.txt", Content("n-web", 1));
        await SettleAsync(world, passes: 4);

        Assert.True(written);
        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("n-local", 1), Content("n-web", 1));
    }

    /// <summary>
    /// Repeated edit conflicts on one file each get their own sibling, none replaces another, and
    /// once settled a further pass sends and changes nothing.
    /// </summary>
    [Fact]
    public async Task RepeatedEditConflictsGetDistinctSiblingsAndSettle()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));

        for (var round = 2; round <= 4; round++)
        {
            world.Write("r", "a.txt", Content("a-local", round));
            world.WebEdit(root, "a.txt", Content("a-web", round));
            await SettleAsync(world);
        }

        AssertSettled(world, root);
        var siblings = Directory.GetFiles(world.RootPath("r"), "a (# Edit conflict *C #).txt");
        Assert.Equal(3, siblings.Length);
        Assert.Equal(
            Enumerable.Range(2, 3).Select(round => Convert.ToHexStringLower(Content("a-local", round))).Order(),
            siblings.Select(sibling => Convert.ToHexStringLower(File.ReadAllBytes(sibling))).Order());
        Assert.Equal(3, world.Driver!.Journal.Conflicts.Open(root.Id).Count);
        Assert.Equal(3, world.RemoteEffects(root).Count(effect => effect.Operation == "create-file" && effect.Path.Contains("(# Edit conflict", StringComparison.Ordinal)));

        var before = world.LocalSnapshot("r");
        await SettleAsync(world);
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(before, world.LocalSnapshot("r"));
    }

    /// <summary>
    /// A file added on the web under a name differing only by case from a local one is never
    /// written over the local file, nothing is renamed back and forth, and the local file's remote copy is kept.
    /// </summary>
    [Fact]
    public async Task WebNameDifferingOnlyByCaseOverwritesNothingAndSettles()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("dir/readme.md", Content("lower", 1)), ("kept.txt", Content("kept", 1)));

        var dir = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "dir")!;
        var upper = world.RemoteTree(root).File(dir, "README.md", Content("upper", 1));
        world.PublishCreated(root, upper);
        for (var pass = 0; pass < 4; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(Content("lower", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "dir/readme.md"), Cancel));
        Assert.Equal(Content("lower", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "dir/readme.md")!.Content);
        Assert.Equal(Content("upper", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "dir/README.md")!.Content);

        var settled = world.LocalSnapshot("r");
        world.RemoteEffects(root);
        await world.PassAsync();
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(settled, world.LocalSnapshot("r"));
    }

    /// <summary>
    /// Names that differ only by Unicode normalisation are distinct names on both sides, and a file
    /// added on the web under one while the other exists locally keeps both.
    /// </summary>
    [Fact]
    public async Task NamesDifferingOnlyByNormalisationAreBothKept()
    {
        await using var world = new DriverWorld();
        var composed = "café.txt";
        var decomposed = "café.txt";
        Assert.NotEqual(composed, decomposed);
        var root = await SyncedAsync(world, (composed, Content("composed", 1)), ("kept.txt", Content("kept", 1)));

        world.WebAdd(root, decomposed, Content("decomposed", 1));
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.Equal(Content("composed", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), composed), Cancel));
        Assert.Equal(Content("decomposed", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), decomposed), Cancel));
        Assert.Equal(3, world.LocalSnapshot("r").Count);
        Assert.True(Encoding.UTF8.GetByteCount(composed) < Encoding.UTF8.GetByteCount(decomposed));
    }

    private static string Sha1Hex(byte[] content) => Convert.ToHexStringLower(DriveLinux.Testing.Sha1.Of(content));

    /// <summary>The identity the root's local client reports for an object, found by listing its directory.</summary>
    private static async Task<long> LocalIdOfAsync(DriverWorld world, RegisteredRoot root, string relativePath)
    {
        var client = world.Driver!.LocalClient(root.Id);
        var directory = NodeInfo<long>.Directory().WithId(root.Binding.RootNodeId).WithPath(string.Empty);
        foreach (var part in relativePath.Split('/'))
        {
            NodeInfo<long>? found = null;
            await foreach (var child in client.EnumerateAsync(directory, Cancel))
            {
                if (child.Name == part)
                {
                    found = child;
                }
            }

            directory = found ?? throw new InvalidOperationException($"{relativePath} is not in the root");
        }

        return directory.Id;
    }

    private static string Resolution(RegisteredRoot root, long conflictId, string action) =>
        new System.Text.Json.Nodes.JsonObject { ["root_id"] = root.Id, ["conflict_id"] = conflictId, ["action"] = action }.ToJsonString();

    /// <summary>
    /// An edit conflict on a file whose name is near the 255 bytes Linux allows, in characters outside ASCII, settles with
    /// both versions. The web's edit arrives through a temporary name and the local edit is kept under a conflict name,
    /// each longer than the original; cut to 255 characters, as the engine's own factory cuts, each would pass the limit
    /// in bytes and fail at every pass, so each is cut in bytes, between whole characters.
    /// </summary>
    [Fact]
    public async Task EditConflictOnANameNearTheLimitInBytesKeepsBothVersions()
    {
        var name = string.Concat(Enumerable.Repeat("é", 123)) + ".txt";
        Assert.Equal(250, Encoding.UTF8.GetByteCount(name));
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, (name, Content("a", 1)), ("kept.txt", Content("kept", 1)));

        world.Write("r", name, Content("a-local", 2));
        world.WebEdit(root, name, Content("a-web", 2));
        await SettleAsync(world);

        AssertSettled(world, root);
        AssertHoldsBoth(world, root, Content("a-local", 2), Content("a-web", 2));
        var sibling = Assert.Single(Directory.GetFiles(world.RootPath("r"), "*(# Edit conflict *C #).txt"));
        Assert.InRange(Encoding.UTF8.GetByteCount(Path.GetFileName(sibling)), 1, 255);
        Assert.Equal(Content("a-local", 2), await File.ReadAllBytesAsync(sibling, Cancel));
        Assert.Equal(Content("a-web", 2), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), name), Cancel));
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.DoesNotContain(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State is AttemptState.Uncertain or AttemptState.Dispatched);
    }

    /// <summary>Both contents are present on both sides, each exactly once.</summary>
    private static void AssertHoldsBoth(DriverWorld world, RegisteredRoot root, byte[] first, byte[] second)
    {
        foreach (var snapshot in new[] { world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot() })
        {
            foreach (var content in new[] { first, second })
            {
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
                Assert.Single(snapshot.Values, value => value == digest);
            }
        }
    }
}
