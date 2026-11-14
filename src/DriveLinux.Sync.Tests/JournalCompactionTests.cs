using DriveLinux.Local;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The journal keeps what still governs and a tail of what settled, so its size follows the work a root has pending and
/// not the history it has synchronised: settled attempts, receipts and suppressions older than the newest of their kind
/// are deleted, and everything that can still decide what the client does is kept at any age.
/// </summary>
public sealed class JournalCompactionTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The bounds as numbers, since a test of each mechanism takes its bound from the code and so cannot notice it changing.</summary>
    [Fact]
    public void TheQueueAndRetentionBoundsAreTheOnesStated()
    {
        Assert.Equal(1024, AdmittedOperations.MostOpen);
        Assert.Equal(256, AdmittedOperations.LongestLabel);
        Assert.Equal(16 * 1024, AdmittedOperations.LongestResult);
        Assert.Equal(4096, AdmittedOperations.LongestSettledPayload);
    }

    /// <summary>
    /// Settled records beyond the tail go; uncertain and dispatched attempts, commits the engine has not recorded,
    /// unsettled receipts, active suppressions, conflicts and operations stay however old they are.
    /// </summary>
    [Fact]
    public void SettledRecordsBeyondTheTailAreDeletedAndWhatGovernsIsKept()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal, settledTail: 2, compactionStride: 1);
        Attempt(journal, "seen", AttemptState.Committed, seen: true);
        Attempt(journal, "refused", AttemptState.NotCommitted);
        Attempt(journal, "withdrawn", AttemptState.Withdrawn);
        Attempt(journal, "adopted", AttemptState.Adopted, seen: true);
        Attempt(journal, "unseen", AttemptState.Committed);
        Attempt(journal, "uncertain", AttemptState.Uncertain);
        Attempt(journal, "dispatched", AttemptState.Dispatched);
        Attempt(journal, "newer", AttemptState.Committed, seen: true);
        Attempt(journal, "newest", AttemptState.NotCommitted);

        var settled = Receipt(journal, settled: true);
        var unsettled = Receipt(journal, settled: false);
        var newerReceipt = Receipt(journal, settled: true);
        var newestReceipt = Receipt(journal, settled: true);

        Suppression(journal, "ended", ended: true);
        Suppression(journal, "active", ended: false);
        Suppression(journal, "newer", ended: true);
        Suppression(journal, "newest", ended: true);

        var decided = journal.Conflicts.Record(1, Facts(), At);
        journal.Conflicts.Decide(decided, "kept both");
        journal.Operations.Admit("pause", 1, "key", "{}", "test", null, At);

        Assert.Equal(6, journal.CompactSettled());

        Assert.Equal(["dispatched", "newer", "newest", "uncertain", "unseen"], Kept(journal));
        Assert.Equal([unsettled, newerReceipt, newestReceipt], Ids(journal, "SELECT id FROM local_commits ORDER BY id"));
        Assert.DoesNotContain(settled, Ids(journal, "SELECT id FROM local_commits"));
        Assert.Equal(["active", "newer", "newest"], Strings(journal, "SELECT remote_id FROM suppressions ORDER BY rowid"));
        Assert.Equal("active", Assert.Single(journal.Suppressions.Active(1, "epoch")));
        Assert.Equal([decided], Ids(journal, "SELECT id FROM conflicts"));
        Assert.NotNull(journal.Operations.ByKey("key"));
        Assert.Equal(0, journal.CompactSettled());
    }

    /// <summary>Settled operations go the way of every other settled record; one still to be carried out stays at any age.</summary>
    [Fact]
    public void ASettledOperationBeyondTheTailIsDeletedAndAnOpenOneKept()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal, settledTail: 1, compactionStride: 1);
        var open = journal.Operations.Admit("pause", 1, "open", "{}", "test", null, At).Operation;
        var old = journal.Operations.Admit("pause", 1, "old", "{}", "test", null, At).Operation;
        var newest = journal.Operations.Admit("pause", 1, "newest", "{}", "test", null, At).Operation;
        journal.Operations.SetState(old.OperationId, OperationState.Completed, "done", At);
        journal.Operations.SetState(newest.OperationId, OperationState.Completed, "done", At);

        journal.CompactSettled();

        Assert.NotNull(journal.Operations.Find(open.OperationId));
        Assert.Null(journal.Operations.Find(old.OperationId));
        Assert.NotNull(journal.Operations.Find(newest.OperationId));
    }

    /// <summary>A settled operation is never applied again, so long arguments are not kept with it, and a short one's are.</summary>
    [Fact]
    public void LongArgumentsAreDroppedOnceAnOperationHasSettled()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        var longPayload = $"{{\"padding\":\"{new string('x', AdmittedOperations.LongestSettledPayload + 1)}\"}}";
        var wide = journal.Operations.Admit("pause", 1, "wide", longPayload, "test", null, At).Operation;
        var narrow = journal.Operations.Admit("pause", 1, "narrow", "{\"a\":1}", "test", null, At).Operation;

        Assert.Equal(longPayload, journal.Operations.Payload(wide.OperationId));
        journal.Operations.SetState(wide.OperationId, OperationState.Completed, "done", At);
        journal.Operations.SetState(narrow.OperationId, OperationState.Failed, "no", At);

        Assert.Equal(string.Empty, journal.Operations.Payload(wide.OperationId));
        Assert.Equal("{\"a\":1}", journal.Operations.Payload(narrow.OperationId));
        Assert.Equal("wide", journal.Operations.Find(wide.OperationId)!.IdempotencyKey);
    }

    /// <summary>A key and a caller label stay for as long as their operation does, so neither may follow what a caller sends.</summary>
    [Fact]
    public void AKeyOrCallerPastTheLongestIsRefused()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        var longest = new string('x', AdmittedOperations.LongestLabel);

        journal.Operations.Admit("pause", 1, longest, "{}", longest, null, At);

        Assert.Equal("invalid_arguments", Assert.Throws<AdmissionRefusedException>(() => journal.Operations.Admit("pause", 1, longest + "x", "{}", "test", null, At)).Code);
        Assert.Equal("invalid_arguments", Assert.Throws<AdmissionRefusedException>(() => journal.Operations.Admit("pause", 1, "other", "{}", longest + "x", null, At)).Code);
    }

    /// <summary>An operation an earlier build admitted under a longer key can still be followed by it after an upgrade; a new one is refused.</summary>
    [Fact]
    public void AKeyPastTheLongestAdmittedByAnEarlierBuildIsStillFollowed()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        var longKey = new string('x', AdmittedOperations.LongestLabel + 44);
        var first = journal.Operations.Admit("reconcile", 1, "short", "{}", null, null, At);
        using (var update = journal.Connection.CreateCommand())
        {
            update.CommandText = "UPDATE operations SET idempotency_key = $key";
            update.Parameters.AddWithValue("$key", longKey);
            update.ExecuteNonQuery();
        }

        var again = journal.Operations.Admit("reconcile", 1, longKey, "{}", null, null, At);

        Assert.False(again.IsNew);
        Assert.Equal(first.Operation.OperationId, again.Operation.OperationId);
        Assert.Equal("invalid_arguments", Assert.Throws<AdmissionRefusedException>(() => journal.Operations.Admit("reconcile", 1, longKey + "y", "{}", null, null, At)).Code);
    }

    /// <summary>A result can repeat what its request named, so what is kept of it is cut to the longest.</summary>
    [Fact]
    public void ALongResultIsCutWhenItIsRecorded()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        var operation = journal.Operations.Admit("pause", 1, "wide", "{}", "test", null, At).Operation;

        journal.Operations.SetState(operation.OperationId, OperationState.Failed, new string('r', AdmittedOperations.LongestResult + 1), At);

        Assert.Equal(AdmittedOperations.LongestResult, journal.Operations.Find(operation.OperationId)!.Result!.Length);
    }

    /// <summary>Work a caller queues faster than it is carried out is refused once enough is waiting.</summary>
    [Fact]
    public void AnOperationPastTheMostThatMayWaitIsRefused()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        for (var index = 0; index < AdmittedOperations.MostOpen; index++)
        {
            journal.Operations.Admit("reconcile", 1, $"key-{index}", "{}", "test", null, At);
        }

        var refused = Assert.Throws<AdmissionRefusedException>(() => journal.Operations.Admit("reconcile", 1, "one-more", "{}", "test", null, At));

        Assert.Equal("too_many_open", refused.Code);
    }

    /// <summary>What undoes a full queue is carried out as it is admitted, so a queue of blocked work can never shut it out.</summary>
    [Fact]
    public void WhatUndoesAFullQueueIsStillAdmitted()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal);
        for (var index = 0; index < AdmittedOperations.MostOpen; index++)
        {
            journal.Operations.Admit("reconcile", 1, $"key-{index}", "{}", "test", null, At);
        }

        foreach (var kind in new[] { "pause", "resume", "cancel", "export_recovery", "discard_recovery", "resolve_conflict", "sign_out" })
        {
            Assert.True(journal.Operations.Admit(kind, 1, $"undo-{kind}", "{}", "test", null, At).IsNew, kind);
        }
    }

    /// <summary>A journal that kept its whole history is compacted when it opens, so an upgraded root starts bounded.</summary>
    [Fact]
    public void AJournalHoldingItsHistoryIsCompactedWhenItOpens()
    {
        using var place = new Place();
        using (var journal = new OperationJournal(place.Journal, settledTail: 100, compactionStride: 100))
        {
            for (var index = 0; index < 10; index++)
            {
                Attempt(journal, $"a{index}", AttemptState.Committed, seen: true);
            }

            Assert.Equal(0, journal.CompactSettled());
        }

        using var reopened = new OperationJournal(place.Journal, settledTail: 3, compactionStride: 100);
        Assert.Equal(["a7", "a8", "a9"], Kept(reopened));
    }

    /// <summary>
    /// A backlog larger than one batch is compacted whole, and a journal that sheds most of its rows gives the space back,
    /// so its file does not stay at its largest.
    /// </summary>
    [Fact]
    public void ABacklogOfManyBatchesIsCompactedAndItsSpaceGivenBack()
    {
        using var place = new Place();
        using (var journal = new OperationJournal(place.Journal, settledTail: 10_000, compactionStride: 10_000))
        {
            using var transaction = journal.Connection.BeginTransaction();
            using var insert = journal.Connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO attempts (attempt_id, root_id, kind, target, name, state, recorded_at, result_id, engine_recorded)
                VALUES ($id, 1, 'CreateFile', 'folder', $id, 'Committed', '2026-10-19T00:00:00Z', $id, 1)
                """;
            var id = insert.Parameters.AddWithValue("$id", string.Empty);
            for (var index = 0; index < (OperationJournal.CompactionBatch * 2) + 5_000; index++)
            {
                id.Value = $"attempt-{index:D6}-{new string('x', 200)}";
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        var before = new FileInfo(place.Journal).Length;
        using var reopened = new OperationJournal(place.Journal, settledTail: 10, compactionStride: 10_000);

        Assert.Equal(10, reopened.Attempts.All(1).Count);
        Assert.Equal(0, Ids(reopened, "PRAGMA freelist_count").Single());
        Assert.True(Ids(reopened, "PRAGMA page_count").Single() * Ids(reopened, "PRAGMA page_size").Single() < before / 10, $"{before} bytes before");
    }

    /// <summary>Compaction waits until its kind has gained a stride of records, so a pass that records little costs nothing.</summary>
    [Fact]
    public void CompactionWaitsForTheStride()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal, settledTail: 2, compactionStride: 5);
        for (var index = 0; index < 4; index++)
        {
            Attempt(journal, $"a{index}", AttemptState.Withdrawn);
        }

        Assert.Equal(0, journal.CompactSettled());
        Assert.Equal(4, journal.Attempts.All(1).Count);

        Attempt(journal, "a4", AttemptState.Withdrawn);
        Assert.Equal(3, journal.CompactSettled());
        Assert.Equal(["a3", "a4"], Kept(journal));
    }

    /// <summary>An object removed again after its ended suppression was compacted is suppressed again.</summary>
    [Fact]
    public void ARemovalRecordedAgainAfterCompactionSuppresses()
    {
        using var place = new Place();
        using var journal = new OperationJournal(place.Journal, settledTail: 1, compactionStride: 1);
        Suppression(journal, "again", ended: true);
        Suppression(journal, "other", ended: true);
        Assert.Equal(1, journal.CompactSettled());

        journal.Suppressions.Record(1, "epoch", "again", At);

        Assert.Equal("again", Assert.Single(journal.Suppressions.Active(1, "epoch")));
    }

    private static void Attempt(OperationJournal journal, string id, AttemptState state, bool seen = false)
    {
        journal.Attempts.Dispatch(new Attempt(id, 1, AttemptKind.CreateFile, "folder", id, AttemptState.Dispatched), At);
        if (state is AttemptState.Committed or AttemptState.Adopted)
        {
            journal.Attempts.SettleWithResult(id, state, $"node-{id}", "revision");
        }
        else if (state != AttemptState.Dispatched)
        {
            journal.Attempts.Settle(id, state);
        }

        if (seen)
        {
            journal.Attempts.MarkSeenByEngine([id]);
        }
    }

    private static long Receipt(OperationJournal journal, bool settled)
    {
        var receipt = journal.LocalCommits.Record(1, new LocalCommit(LocalCommitKind.NewFile, "folder", "name", 7, null, null, new byte[20]), At);
        if (settled)
        {
            journal.LocalCommits.Settle(receipt);
        }

        return receipt;
    }

    private static void Suppression(OperationJournal journal, string remoteId, bool ended)
    {
        journal.Suppressions.Record(1, "epoch", remoteId, At);
        if (ended)
        {
            journal.Suppressions.End(1, "epoch", remoteId, "gone for good from the remote", At);
        }
    }

    private static IEnumerable<string> Kept(OperationJournal journal) =>
        journal.Attempts.All(1).Select(attempt => attempt.AttemptId).Order(StringComparer.Ordinal);

    private static ConflictFacts Facts() => new("edit", "a.txt", "a (conflict).txt", "node", 7, null, null, []);

    private static List<long> Ids(OperationJournal journal, string sql)
    {
        using var command = journal.Connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static List<string> Strings(OperationJournal journal, string sql)
    {
        using var command = journal.Connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    /// <summary>A directory of its own for one journal, removed afterwards.</summary>
    private sealed class Place : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("pdl-compact-");

        public string Journal => Path.Combine(_directory.FullName, "journal.sqlite");

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
