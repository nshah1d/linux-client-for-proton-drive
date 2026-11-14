using DriveLinux.Local;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Uncertain creates made in one folder are settled from one listing of it, however many there are, because a lookup by
/// name lists the whole folder: settled one at a time, a churn's worth of uncertain creates in a large folder cost the
/// attempts times the folder's size in remote reads, enough to outlast the service's start.
/// </summary>
public sealed class AttemptResolutionTests
{
    [Fact]
    public async Task UncertainCreatesInOneFolderAreSettledFromOneListing()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var next = 0;
            var tree = new SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>(
                "remote",
                tree,
                new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: true,
                deletionMovesToTrash: true);
            var folder = tree.Folder(tree.Root, "d");
            for (var index = 0; index < 200; index++)
            {
                tree.File(folder, $"f{index:D3}", Content("other", index));
            }

            const int attempts = 20;
            for (var index = 0; index < attempts; index++)
            {
                journal.Attempts.Dispatch(new Attempt($"a{index}", 1, AttemptKind.CreateFile, folder.Id, $"u{index:D2}", AttemptState.Dispatched), DateTimeOffset.UtcNow);
                journal.Attempts.Settle($"a{index}", AttemptState.Uncertain);
                if (index % 2 == 0)
                {
                    tree.File(folder, $"u{index:D2}", Content("made", index)).AttemptId = $"a{index}";
                }
            }

            var guard = new AttemptGuard(client, new CountingInspector(new SyntheticRemoteInspector(tree, client)), journal, 1, TimeProvider.System);
            var counters = new WorkCounters();
            using (WorkLedger.Attribute(counters))
            {
                await guard.ReconcileAtStartAsync(_ => (true, null), TestContext.Current.CancellationToken);
            }

            Assert.Equal(1L, counters[WorkKind.RemoteInspections]);
            var states = journal.Attempts.All(1).ToDictionary(attempt => attempt.AttemptId, attempt => attempt.State);
            Assert.All(Enumerable.Range(0, attempts), index => Assert.Equal(index % 2 == 0 ? AttemptState.Committed : AttemptState.Uncertain, states[$"a{index}"]));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Uncertain creates made in a folder now in Trash, and an uncertain revision of a file now in Trash, are settled as
    /// withdrawn, from one read of each, since nothing they made can appear in the root; left uncertain, a folder that
    /// can no longer be listed would hold them, and be read again, for ever.
    /// </summary>
    [Fact]
    public async Task AttemptsWhoseTargetLeftTheRootAreWithdrawn()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var next = 0;
            var tree = new SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>(
                "remote",
                tree,
                new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: true,
                deletionMovesToTrash: true);
            var folder = tree.Folder(tree.Root, "gone");
            var file = tree.File(tree.Root, "edited.bin", Content("edited", 1));
            for (var index = 0; index < 10; index++)
            {
                journal.Attempts.Dispatch(new Attempt($"c{index}", 1, AttemptKind.CreateFile, folder.Id, $"u{index}", AttemptState.Dispatched), DateTimeOffset.UtcNow);
                journal.Attempts.Settle($"c{index}", AttemptState.Uncertain);
            }

            journal.Attempts.Dispatch(new Attempt("r0", 1, AttemptKind.CreateRevision, file.Id, "edited.bin", AttemptState.Dispatched), DateTimeOffset.UtcNow);
            journal.Attempts.Settle("r0", AttemptState.Uncertain);
            tree.Remove(folder);
            tree.Remove(file);

            var guard = new AttemptGuard(client, new CountingInspector(new SyntheticRemoteInspector(tree, client)), journal, 1, TimeProvider.System);
            var counters = new WorkCounters();
            using (WorkLedger.Attribute(counters))
            {
                await guard.ReconcileAtStartAsync(_ => (true, null), TestContext.Current.CancellationToken);
                await guard.SettleAbandonedAsync(engineSettled: true, TestContext.Current.CancellationToken);
            }

            Assert.All(journal.Attempts.All(1), attempt => Assert.Equal(AttemptState.Withdrawn, attempt.State));
            Assert.Equal(2L, counters[WorkKind.RemoteInspections]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Uncertain revisions of many files are settled from one read of all the files, however many there are: those whose
    /// file left the root are withdrawn, and those whose file is live without carrying their identifier never committed.
    /// </summary>
    [Fact]
    public async Task UncertainRevisionsOfManyFilesAreSettledFromOneRead()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var next = 0;
            var tree = new SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>(
                "remote",
                tree,
                new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: true,
                deletionMovesToTrash: true);
            var folder = tree.Folder(tree.Root, "d");
            const int revisions = 20;
            for (var index = 0; index < revisions; index++)
            {
                var file = tree.File(folder, $"f{index:D2}.bin", Content("revised", index));
                journal.Attempts.Dispatch(new Attempt($"r{index}", 1, AttemptKind.CreateRevision, file.Id, file.Name, AttemptState.Dispatched), DateTimeOffset.UtcNow);
                journal.Attempts.Settle($"r{index}", AttemptState.Uncertain);
                if (index % 2 == 0)
                {
                    tree.Remove(file);
                }
            }

            var guard = new AttemptGuard(client, new CountingInspector(new SyntheticRemoteInspector(tree, client)), journal, 1, TimeProvider.System);
            var counters = new WorkCounters();
            using (WorkLedger.Attribute(counters))
            {
                await guard.SettleAbandonedAsync(engineSettled: true, TestContext.Current.CancellationToken);
            }

            Assert.Equal(1L, counters[WorkKind.RemoteInspections]);
            var states = journal.Attempts.All(1).ToDictionary(attempt => attempt.AttemptId, attempt => attempt.State);
            Assert.All(Enumerable.Range(0, revisions), index => Assert.Equal(index % 2 == 0 ? AttemptState.Withdrawn : AttemptState.NotCommitted, states[$"r{index}"]));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A batched read that leaves a revision's file out of its answer leaves that revision uncertain, as an unreadable
    /// answer does, while the files it did answer settle.
    /// </summary>
    [Fact]
    public async Task ARevisionLeftOutOfABatchedAnswerStaysUncertain()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var next = 0;
            var tree = new SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>(
                "remote",
                tree,
                new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: true,
                deletionMovesToTrash: true);
            var folder = tree.Folder(tree.Root, "d");
            var left = tree.File(folder, "left.bin", Content("left", 1));
            var answered = tree.File(folder, "answered.bin", Content("answered", 1));
            foreach (var (id, file) in new[] { ("r-left", left), ("r-answered", answered) })
            {
                journal.Attempts.Dispatch(new Attempt(id, 1, AttemptKind.CreateRevision, file.Id, file.Name, AttemptState.Dispatched), DateTimeOffset.UtcNow);
                journal.Attempts.Settle(id, AttemptState.Uncertain);
            }

            var inspector = new SyntheticRemoteInspector(tree, client) { OmitsFromBatch = id => id == left.Id };
            var guard = new AttemptGuard(client, inspector, journal, 1, TimeProvider.System);
            await guard.SettleAbandonedAsync(engineSettled: true, TestContext.Current.CancellationToken);

            var states = journal.Attempts.All(1).ToDictionary(attempt => attempt.AttemptId, attempt => attempt.State);
            Assert.Equal(AttemptState.Uncertain, states["r-left"]);
            Assert.Equal(AttemptState.NotCommitted, states["r-answered"]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The commits a pass finds the engine holding are marked in one transaction, however many there are: a seed leaves a
    /// commit for every file, and a synced write for each would cost the seed a write and a sync for every file.
    /// </summary>
    [Fact]
    public async Task CommitsTheEngineHoldsAreMarkedInOneTransaction()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var (tree, guard) = Remote(journal);
            const int commits = 50;
            for (var index = 0; index < commits; index++)
            {
                var made = tree.File(tree.Root, $"f{index}", Content("made", index));
                journal.Attempts.Dispatch(new Attempt($"c{index}", 1, AttemptKind.CreateFile, tree.Root.Id, $"f{index}", AttemptState.Dispatched), DateTimeOffset.UtcNow);
                journal.Attempts.SettleWithResult($"c{index}", AttemptState.Committed, made.Id, resultRevision: null);
            }

            var transactions = 0;
            SQLitePCL.raw.sqlite3_commit_hook(journal.Connection.Handle, _ => { transactions++; return 0; }, null);
            try
            {
                Assert.False(await guard.MarkSeenByEngineAsync(_ => (true, null), TestContext.Current.CancellationToken));
            }
            finally
            {
                SQLitePCL.raw.sqlite3_commit_hook(journal.Connection.Handle, null, null);
            }

            Assert.Equal(1, transactions);
            Assert.Empty(journal.Attempts.CommitsNotSeenByEngine(1));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A commit Proton answered with a node it does not hold is never marked as held: it stays to be read again, is listed
    /// as failing on the remote side, and the pass asks for a whole read, while the commits Proton does hold are marked, all
    /// from one read of the remote.
    /// </summary>
    [Fact]
    public async Task ACommitProtonDoesNotHoldIsListedAndNeverMarked()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-attempts-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            var (tree, guard) = Remote(journal);
            var made = tree.File(tree.Root, "held.txt", Content("held", 1));
            journal.Attempts.Dispatch(new Attempt("held", 1, AttemptKind.CreateFile, tree.Root.Id, "held.txt", AttemptState.Dispatched), DateTimeOffset.UtcNow);
            journal.Attempts.SettleWithResult("held", AttemptState.Committed, made.Id, resultRevision: null);
            journal.Attempts.Dispatch(new Attempt("phantom", 1, AttemptKind.CreateFile, tree.Root.Id, "phantom.txt", AttemptState.Dispatched), DateTimeOffset.UtcNow);
            journal.Attempts.SettleWithResult("phantom", AttemptState.Committed, "node-proton-never-made", resultRevision: null);
            var counters = new WorkCounters();

            bool wholeRead;
            using (WorkLedger.Attribute(counters))
            {
                wholeRead = await guard.MarkSeenByEngineAsync(_ => (true, null), TestContext.Current.CancellationToken);
            }

            Assert.True(wholeRead);
            Assert.Equal(1L, counters[WorkKind.RemoteInspections]);
            Assert.Equal("phantom", Assert.Single(journal.Attempts.CommitsNotSeenByEngine(1)).Attempt.AttemptId);
            var failure = Assert.Single(guard.Unconfirmed);
            Assert.Equal(("phantom.txt", "Remote", FileSystemErrorCode.IntegrityFailure), (failure.Path, failure.Side, failure.Code));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static (SyntheticTree<string> Tree, AttemptGuard Guard) Remote(OperationJournal journal)
    {
        var next = 0;
        var tree = new SyntheticTree<string>(() => $"node-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
        var client = new SyntheticFileSystemClient<string>(
            "remote",
            tree,
            new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
            readsExposeContentStream: false,
            writesVerifyChecksum: true,
            deletionMovesToTrash: true);
        return (tree, new AttemptGuard(client, new CountingInspector(new SyntheticRemoteInspector(tree, client)), journal, 1, TimeProvider.System));
    }
}
