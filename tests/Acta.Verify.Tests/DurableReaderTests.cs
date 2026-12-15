using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Verify.Tests;

/// <summary>
/// DurableReader selects trial rows without relying on monotonic job ids: workload rows carrying lower ids than
/// system or seeded background rows are still observed, counted, and reconciled.
/// </summary>
public sealed class DurableReaderTests
{
    [Fact]
    public async Task Reads_and_counts_workload_rows_with_ids_below_system_and_background_rows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "acta-verify-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var provider = new OwnedProvider("sqlite", dir);
            await provider.ProvisionAsync(Protocol.Plan("quick", ["sqlite"], 1), false, TestContext.Current.CancellationToken);
            await using (var db = await provider.OpenAsync(TestContext.Current.CancellationToken))
            {
                await ExecuteAsync(
                    db,
                    $"""
                    CREATE TABLE {provider.Table("namespaces")} (namespace_id INTEGER PRIMARY KEY, namespace_name TEXT);
                    CREATE TABLE {provider.Table("definitions")} (definition_id INTEGER PRIMARY KEY, definition_name TEXT);
                    CREATE TABLE {provider.Table("jobs")} (
                        job_id INTEGER PRIMARY KEY,
                        namespace_id INTEGER,
                        definition_id INTEGER,
                        idempotency_key TEXT,
                        parent_job_id INTEGER,
                        lineage_root_job_id INTEGER
                    );
                    CREATE TABLE {provider.Table("jobs_state")} (
                        job_id INTEGER PRIMARY KEY,
                        job_status_code INTEGER,
                        next_run_at_utc INTEGER,
                        leased_by_worker_id INTEGER,
                        result BLOB,
                        execution_number INTEGER,
                        modified_at_utc INTEGER
                    );
                    CREATE TABLE {provider.Table("steps")} (
                        job_id INTEGER,
                        step_name TEXT,
                        step_status_code INTEGER,
                        result BLOB,
                        modified_at_utc INTEGER
                    );
                    CREATE TABLE {provider.Table("checkpoints")} (job_id INTEGER, checkpoint_kind_code INTEGER, checkpoint_name TEXT);
                    CREATE TABLE {provider.Table("events")} (event_code INTEGER);
                    CREATE TABLE {provider.Table("alerts")} (alert_kind_code INTEGER, resolved_at_utc INTEGER);
                    CREATE TABLE {provider.Table("locks")} (lock_kind_code INTEGER);
                    INSERT INTO {provider.Table("namespaces")} VALUES (1, 'verify');
                    INSERT INTO {provider.Table("definitions")} VALUES (1, 'sys.alerts'), (2, 'work');
                    -- System job at 500 and background root 400 (with its own child 401 and step) sit ABOVE workload
                    -- roots -5 (unkeyed), 10 (with child 11), and 12 (simulating cached or countdown ids).
                    INSERT INTO {provider.Table("jobs")} VALUES
                        (500, 1, 1, NULL, NULL, NULL),
                        (400, 1, 2, 'history-0', NULL, NULL),
                        (401, 1, 2, 'sys.child.bg', 400, 400),
                        (-5,  1, 2, NULL, NULL, NULL),
                        (10,  1, 2, 'root-0', NULL, NULL),
                        (11,  1, 2, 'sys.child.abc', 10, 10),
                        (12,  1, 2, 'root-1', NULL, NULL);
                    INSERT INTO {provider.Table("jobs_state")} VALUES
                        (500, 10, 1000, NULL, NULL, 0, 1000),
                        (400, 100, NULL, NULL, NULL, 1, 1000),
                        (401, 50, NULL, 8, NULL, 1, 1000),
                        (-5,  100, NULL, NULL, NULL, 1, 1500),
                        (10,  100, NULL, NULL, NULL, 1, 2000),
                        (11,  50, NULL, 7, NULL, 1, 2000),
                        (12,  10, 2000, NULL, NULL, 0, 1500);
                    INSERT INTO {provider.Table("steps")} VALUES
                        (400, 'step-1', 100, NULL, 1000),
                        (10,  'step-1', 100, NULL, 2000);
                    -- One of each handler write the totals count, beside rows they skip: a reserved variable name, a
                    -- system job's variable, another event, an alert of another kind, a rate meter. A concurrency slot counts as a lock does.
                    INSERT INTO {provider.Table("checkpoints")} VALUES
                        (10, 10, 'var-1'), (10, 10, 'sys.deadline'), (10, 40, 'sys.progress'), (500, 10, 'var-1');
                    INSERT INTO {provider.Table("events")} VALUES (15), (15), (14);
                    INSERT INTO {provider.Table("alerts")} VALUES (40, 1000), (40, NULL), (30, 1000);
                    INSERT INTO {provider.Table("locks")} VALUES (10), (20), (30);
                    """
                );
            }

            var reader = new DurableReader(provider);
            var ct = TestContext.Current.CancellationToken;

            List<DurableRow> roots = [];
            await foreach (var page in reader.RootPagesAsync(ct, excludeBackground: true))
            {
                roots.AddRange(page);
            }
            // Negative unkeyed root (-5) and workload roots (10, 12) are all observed; sys (500) and history-0 (400) are excluded.
            Assert.Equal(["unkeyed--5", "root-0", "root-1"], roots.Select(r => r.Key).ToArray());

            // Unfinished workload roots excludes sys.alerts (500) and history-0 (400), leaving only root-1 (12).
            Assert.Equal(1L, await reader.UnfinishedRootsAsync(ct, excludeBackground: true));

            // TreeTotals counts child 11 and step-1 on root 10 while excluding background child 401 and step on 400, and
            // one of each handler write.
            Assert.Equal(new TreeTotals(1, 0, 1, 1, 1, 2, 1, 1, 2), await reader.TreeTotalsAsync(ct, excludeBackground: true));

            // LiveChildChecks catches executing child 11 under terminal root 10 and skips background child 401.
            var liveChecks = await reader.LiveChildChecksAsync([], ct, excludeBackground: true);
            Assert.Single(liveChecks);
            Assert.Equal("root-0", liveChecks[0].Identity);

            // SystemJobIds and RemainingCount exclude sys.alerts (500) without an id range.
            var sysIds = await reader.SystemJobIdsAsync(ct);
            Assert.Equal([500L], sysIds);
            // Ready/Executing rows outside 500: 401 (Executing), 11 (Executing), 12 (Ready) = 3.
            Assert.Equal(3L, await reader.RemainingCountAsync(sysIds, ct));
            Assert.Equal(6L, await reader.NonSystemJobCountAsync(ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    private static async Task ExecuteAsync(System.Data.Common.DbConnection db, string sql)
    {
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
