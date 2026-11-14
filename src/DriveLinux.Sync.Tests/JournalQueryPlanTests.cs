using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Every journal query a pass makes finds its rows through an index on what they still wait for, never by reading the
/// table, and compaction finds the settled records it deletes through an index on what settled them. The journal holds
/// the newest settled records of each kind and every decided conflict beside what still waits, so a query that scans
/// would cost every pass all of them even when it has nothing to do, and a compaction that scans would cost what it keeps
/// as well as what it deletes. SQLite's own plan for each statement is the proof.
/// </summary>
public sealed class JournalQueryPlanTests
{
    /// <summary>Each query, the index that must serve it, and its parameters.</summary>
    /// <remarks>
    /// The index is named because a search through another can still read history: the suppressions' primary key finds a
    /// root's epoch, and then every removal ever ended within it.
    /// </remarks>
    public static TheoryData<string, string, string, string[]> PassQueries => new()
    {
        { "commits the engine has not recorded", AttemptRecords.CommitsNotSeenSql, "attempts_unseen", ["$root", "$committed", "$adopted"] },
        { "a root's uncertain attempts", AttemptRecords.UncertainForRootSql, "attempts_by_state", ["$root", "$state"] },
        { "unsettled download commits", LocalCommitRecords.UnsettledSql, "local_commits_unsettled", ["$root"] },
        { "active suppressions", SuppressionRecords.ActiveSql, "suppressions_active", ["$root", "$epoch"] },
        { "a batch's active suppressions", SuppressionRecords.ActiveAmongSql(2), "sqlite_autoindex_suppressions_1", ["$root", "$epoch", "$id0", "$id1"] },
        { "a page of active suppressions", SuppressionRecords.ActivePageSql, "suppressions_active", ["$root", "$epoch", "$after", "$limit"] },
        { "open conflicts", ConflictRecords.OpenSql, "conflicts_open", ["$root"] },
    };

    /// <summary>
    /// Each compaction statement, the index that must find the settled records it deletes, and its parameters. A batch is
    /// chosen in a subquery and deleted by row, so the plan has a search by row beside the search through the index.
    /// </summary>
    public static TheoryData<string, string, string, string[]> CompactionStatements => new()
    {
        { "settled commits compacted", AttemptRecords.SeenCommitsThroughSql, "attempts_unseen", ["$cut", "$batch", "$committed", "$adopted"] },
        { "ended attempts compacted", AttemptRecords.EndedThroughSql, "attempts_by_state", ["$cut", "$batch", "$notCommitted", "$withdrawn"] },
        { "settled receipts compacted", LocalCommitRecords.SettledThroughSql, "local_commits_unsettled", ["$cut", "$batch"] },
        { "ended suppressions compacted", SuppressionRecords.EndedThroughSql, "suppressions_ended", ["$cut", "$batch"] },
    };

    [Theory]
    [MemberData(nameof(PassQueries))]
    public void PassQueriesSearchTheirIndexAndNeverScan(string query, string sql, string index, string[] parameters)
    {
        var plan = Plan(sql, parameters);

        Assert.NotEmpty(plan);
        Assert.All(plan, step => Assert.True(
            step.StartsWith("SEARCH ", StringComparison.Ordinal) && step.Contains($" INDEX {index} (", StringComparison.Ordinal),
            $"{query}: {step}"));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(CompactionStatements))]
    public void CompactionFindsTheSettledThroughTheirIndexAndNeverScans(string statement, string sql, string index, string[] parameters)
    {
        var plan = Plan(sql, parameters);

        Assert.Contains(plan, step => step.StartsWith("SEARCH ", StringComparison.Ordinal) && step.Contains($" INDEX {index} (", StringComparison.Ordinal));
        Assert.All(plan.Where(step => !step.StartsWith("LIST SUBQUERY", StringComparison.Ordinal)), step => Assert.True(
            step.StartsWith("SEARCH ", StringComparison.Ordinal) && (step.Contains($" INDEX {index} (", StringComparison.Ordinal) || step.Contains(" USING INTEGER PRIMARY KEY (rowid=?)", StringComparison.Ordinal)),
            $"{statement}: {step}"));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    private static List<string> Plan(string sql, string[] parameters)
    {
        var directory = Directory.CreateTempSubdirectory("pdl-plan-");
        try
        {
            using var journal = new OperationJournal(Path.Combine(directory.FullName, "journal.sqlite"));
            using var command = journal.Connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            foreach (var parameter in parameters)
            {
                command.Parameters.AddWithValue(parameter, parameter is "$root" or "$cut" or "$batch" or "$after" or "$limit" ? 1 : "value");
            }

            var plan = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                plan.Add(reader.GetString(3));
            }

            return plan;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
