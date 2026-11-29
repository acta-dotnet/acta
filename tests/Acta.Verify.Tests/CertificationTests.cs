using System.Text.RegularExpressions;
using Acta.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Verify.Tests;

/// <summary>
/// certify.sql held to Acta: negative controls that plant the breach a check exists to catch and expect the check to
/// name it, and its code literals checked against the enums.
/// </summary>
public sealed class CertificationTests
{
    // The ids the planted rows carry, taken from the enums so a renumbered family moves them.
    private const byte Job = (byte)EntityCode.Job;
    private const byte Succeeded = (byte)EventCode.JobExecutionSucceeded;
    private const byte Note = (byte)EventCode.JobNoteRecorded;

    [Fact]
    public void Namespace_isolation_names_an_attempt_that_ran_on_another_namespaces_worker()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Only the columns the check reads. Job 101 ran on worker 202 of namespace 2; job 102 on its own namespace's worker.
        Execute(
            db,
            $"""
            CREATE TABLE jobs (job_id INTEGER, namespace_id INTEGER);
            CREATE TABLE workers (worker_id INTEGER, namespace_id INTEGER);
            CREATE TABLE events (entity_code INTEGER, entity_id INTEGER, event_code INTEGER, namespace_id INTEGER, worker_id INTEGER);
            INSERT INTO jobs VALUES (101, 1), (102, 1);
            INSERT INTO workers VALUES (201, 1), (202, 2);
            INSERT INTO events VALUES ({Job}, 101, {Succeeded}, 1, 202), ({Job}, 102, {Succeeded}, 1, 201);
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("namespace-isolation");
        using var reader = command.ExecuteReader();
        List<long> jobs = [];
        while (reader.Read())
        {
            jobs.Add(reader.GetInt64(reader.GetOrdinal("job_id")));
        }

        Assert.Equal([101L], jobs);
    }

    [Fact]
    public void Step_replay_names_a_body_run_again_after_its_step_returned()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Job 7's step-1 returned in execution 1, then its body ran again in execution 2: a success erased before the
        // body read its row, so the body noted an ordinary step-body. Job 8's first body was cut short before its
        // success committed, and execution 2 ran it again, which at-least-once allows.
        Execute(
            db,
            $"""
            CREATE TABLE steps (job_id INTEGER, step_name TEXT, step_status_code INTEGER);
            CREATE TABLE events (entity_code INTEGER, entity_id INTEGER, event_code INTEGER, event_message TEXT, execution_number INTEGER);
            INSERT INTO steps VALUES (7, 'step-1', 100), (8, 'step-1', 100);
            INSERT INTO events VALUES
                ({Job}, 7, {Note}, 'step-body step-1', 1), ({Job}, 7, {Note}, 'step-done step-1', 1),
                ({Job}, 7, {Note}, 'step-body step-1', 2), ({Job}, 7, {Note}, 'step-done step-1', 2),
                ({Job}, 8, {Note}, 'step-body step-1', 1),
                ({Job}, 8, {Note}, 'step-body step-1', 2), ({Job}, 8, {Note}, 'step-done step-1', 2);
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("step-replay");
        using var reader = command.ExecuteReader();
        List<(long Job, long Execution)> replays = [];
        while (reader.Read())
        {
            replays.Add((reader.GetInt64(reader.GetOrdinal("job_id")), reader.GetInt64(reader.GetOrdinal("execution_number"))));
        }

        Assert.Equal([(7L, 2L)], replays);
    }

    [Fact]
    public void Lane_order_names_an_overtake_by_its_stamps_whichever_way_the_ids_run()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Both lanes hand out ids against write order. Lane 1 ran in order, although job 2's note carries a lower id than
        // job 1's earlier finish; lane 2 was overtaken, job 4 noting its start before job 3 finished.
        Execute(
            db,
            $"""
            CREATE TABLE jobs_state (job_id INTEGER, lane_id INTEGER, lane_position INTEGER);
            CREATE TABLE events (event_id INTEGER, entity_code INTEGER, entity_id INTEGER, event_code INTEGER, created_at_utc TEXT);
            INSERT INTO jobs_state VALUES (1, 1, 1), (2, 1, 2), (3, 2, 1), (4, 2, 2);
            INSERT INTO events VALUES
                (900, {Job}, 1, {Succeeded}, '2026-01-01T10:00:01.000Z'), (100, {Job}, 2, {Note}, '2026-01-01T10:00:02.000Z'),
                (400, {Job}, 4, {Note}, '2026-01-01T10:00:01.000Z'), (300, {Job}, 3, {Succeeded}, '2026-01-01T10:00:02.000Z');
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("lane-order");
        using var reader = command.ExecuteReader();
        List<(long Earlier, long Later)> overtaken = [];
        while (reader.Read())
        {
            overtaken.Add((reader.GetInt64(reader.GetOrdinal("earlier_job")), reader.GetInt64(reader.GetOrdinal("later_job"))));
        }

        Assert.Equal([(3L, 4L)], overtaken);
    }

    [Fact]
    public void Lane_order_flags_duplicate_lane_positions_even_without_notes()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Execute(
            db,
            $"""
            CREATE TABLE jobs_state (job_id INTEGER, lane_id INTEGER, lane_position INTEGER);
            CREATE TABLE events (event_id INTEGER, entity_code INTEGER, entity_id INTEGER, event_code INTEGER, created_at_utc TEXT);
            INSERT INTO jobs_state VALUES (10, 1, 5), (20, 1, 5);
            INSERT INTO events VALUES
                (1, {Job}, 10, {Succeeded}, '2026-01-01T10:00:01.000Z'),
                (2, {Job}, 20, {Succeeded}, '2026-01-01T10:00:02.000Z');
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("lane-order");
        using var reader = command.ExecuteReader();
        List<(long Earlier, long Later)> violations = [];
        while (reader.Read())
        {
            violations.Add((reader.GetInt64(reader.GetOrdinal("earlier_job")), reader.GetInt64(reader.GetOrdinal("later_job"))));
        }

        Assert.Equal([(10L, 20L)], violations);
    }

    [Fact]
    public void Clock_backsteps_counts_cross_attempt_inversions_and_ignores_cross_job_event_id_order()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Job 1 attempt 2 starts earlier than attempt 1 finished (1 backstep); job 2 has normal cross-attempt order
        // despite lower event ids on attempt 2; job 3 and job 4 have inverted event ids across separate jobs, which
        // cached sequences produce and must not count as a backstep.
        Execute(
            db,
            $"""
            CREATE TABLE events (event_id INTEGER, entity_code INTEGER, entity_id INTEGER, event_code INTEGER, execution_number INTEGER, created_at_utc TEXT);
            INSERT INTO events VALUES
                (500, {Job}, 1, {Note}, 1, '2026-01-01T10:00:05.000Z'),
                (501, {Job}, 1, {Succeeded}, 1, '2026-01-01T10:00:10.000Z'),
                (100, {Job}, 1, {Note}, 2, '2026-01-01T10:00:08.000Z'),
                (101, {Job}, 1, {Succeeded}, 2, '2026-01-01T10:00:12.000Z'),
                (900, {Job}, 2, {Succeeded}, 1, '2026-01-01T10:00:01.000Z'),
                (200, {Job}, 2, {Succeeded}, 2, '2026-01-01T10:00:02.000Z'),
                (950, {Job}, 3, {Succeeded}, 1, '2026-01-01T10:00:20.000Z'),
                (960, {Job}, 4, {Succeeded}, 1, '2026-01-01T10:00:01.000Z');
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("clock-backsteps");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(reader.GetOrdinal("backwards_writes")));
        Assert.Equal(2L, reader.GetInt64(reader.GetOrdinal("attempt_transitions")));
        Assert.False(reader.Read());
    }

    [Fact]
    public void Clock_backsteps_reports_zero_on_empty_events()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Execute(
            db,
            "CREATE TABLE events (event_id INTEGER, entity_code INTEGER, entity_id INTEGER, event_code INTEGER, execution_number INTEGER, created_at_utc TEXT);"
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("clock-backsteps");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0L, reader.GetInt64(reader.GetOrdinal("backwards_writes")));
        Assert.Equal(0L, reader.GetInt64(reader.GetOrdinal("attempt_transitions")));
    }

    [Fact]
    public void The_runner_parses_every_check()
    {
        // The runner reads certify.sql once, in its type initializer, and a statement it cannot place throws there.
        var runner = typeof(FixtureValueV1).Assembly.GetType("Acta.Verify.LedgerValidation", throwOnError: true)!;
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(runner.TypeHandle);
    }

    [Fact]
    public void Every_code_literal_names_its_member_and_holds_its_value()
    {
        var sql = CertifySql();
        Assert.Empty(Regex.Matches(sql, @"[a-z_]+_code\s*(?:=|<>|(?:NOT\s+)?IN\s*\(|BETWEEN)\s*\d+(?!\d)(?!\s*/\*)").Select(m => m.Value));

        var named = Regex.Matches(sql, @"(\d+) /\* ([A-Za-z]+)\.([A-Za-z]+) \*/");
        Assert.NotEmpty(named);
        foreach (Match m in named)
        {
            var type = typeof(JobStatusCode).Assembly.GetType("Acta." + m.Groups[2].Value, throwOnError: true)!;
            var value = Convert.ToInt64(Enum.Parse(type, m.Groups[3].Value), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(
                value == long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                $"{m.Value}: the member is {value}"
            );
        }
    }

    private static string CertifySql()
    {
        using var stream = typeof(FixtureValueV1).Assembly.GetManifestResourceStream("Acta.Verify.Certification.certify.sql")!;
        using var file = new StreamReader(stream);
        return file.ReadToEnd().ReplaceLineEndings("\n");
    }

    /// <summary>The certify.sql statement named <paramref name="name"/>, its comments dropped and its schema prefix empty.</summary>
    private static string Check(string name)
    {
        var statement = CertifySql().Split(";\n").Single(chunk => chunk.Contains($"'{name}' AS check_name", StringComparison.Ordinal));
        return string.Join('\n', statement.Split('\n').Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)))
            .Replace("{s}", "", StringComparison.Ordinal);
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
