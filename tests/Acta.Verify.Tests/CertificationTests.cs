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
    private const byte Job = (byte)EntityKind.Job;
    private const byte Succeeded = (byte)EventCode.JobExecutionSucceeded;
    private const byte Note = (byte)EventCode.JobNoteRecorded;
    private const byte Orphaned = (byte)EventCode.JobExecutionOrphaned;
    private const byte JobFailed = (byte)EventCode.JobFailed;
    private const byte Executing = (byte)JobStatus.Executing;

    [Fact]
    public void The_orphan_total_includes_recurring_system_jobs_and_does_not_hide_unmatched_events()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Execute(
            db,
            $"""
            CREATE TABLE definitions (definition_id INTEGER, definition_name TEXT);
            CREATE TABLE jobs (job_id INTEGER, definition_id INTEGER);
            CREATE TABLE events (entity_code INTEGER, entity_id INTEGER, event_code INTEGER);
            INSERT INTO definitions VALUES (1, 'work'), (2, 'sys.outbox');
            INSERT INTO jobs VALUES (101, 1), (102, 2);
            INSERT INTO events VALUES ({Job}, 101, {Orphaned}), ({Job}, 102, {Orphaned}), ({Job}, 999, {Orphaned}),
                ({Job}, 102, {Succeeded}), ({(byte)EntityKind.Worker}, 102, {(byte)EventCode.WorkerDied});
            """
        );
        Assert.Equal([3L], Named(db, "chaos-was-real", "orphaned_attempts"));
        Assert.Equal([1L], Named(db, "chaos-was-real", "system_orphans"));
        Assert.Equal([1L], Named(db, "chaos-was-real", "workers_marked_dead"));
    }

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
    public void Job_state_names_a_job_and_a_state_row_that_are_not_a_pair_or_name_two_namespaces()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Only the columns the check reads. Job 101's state row says namespace 2; job 102's agrees with its job; job 103 has no
        // state row; state row 104 has no job.
        Execute(
            db,
            """
            CREATE TABLE jobs (job_id INTEGER, namespace_id INTEGER);
            CREATE TABLE jobs_state (job_id INTEGER, namespace_id INTEGER);
            INSERT INTO jobs VALUES (101, 1), (102, 1), (103, 1);
            INSERT INTO jobs_state VALUES (101, 2), (102, 1), (104, 1);
            """
        );

        Assert.Equal([101L, 103L, 104L], Named(db, "job-state", "job_id"));
    }

    [Fact]
    public void Schedule_state_names_a_schedule_and_a_state_row_that_are_not_a_pair_or_name_two_namespaces()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Only the columns the check reads. Schedule 11's state row says namespace 2; schedule 12's agrees with its schedule;
        // schedule 13 has no state row; state row 14 has no schedule.
        Execute(
            db,
            """
            CREATE TABLE schedules (schedule_id INTEGER, namespace_id INTEGER);
            CREATE TABLE schedules_state (schedule_id INTEGER, namespace_id INTEGER);
            INSERT INTO schedules VALUES (11, 1), (12, 1), (13, 1);
            INSERT INTO schedules_state VALUES (11, 2), (12, 1), (14, 1);
            """
        );

        Assert.Equal([11L, 13L, 14L], Named(db, "schedule-state", "schedule_id"));
    }

    [Fact]
    public void Definition_namespace_names_a_job_whose_definition_is_another_namespaces_or_missing()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Only the columns the check reads. Job 101 runs namespace 2's definition; job 102 one of its own namespace; job 103
        // a definition that is not there.
        Execute(
            db,
            """
            CREATE TABLE jobs (job_id INTEGER, namespace_id INTEGER, definition_id INTEGER);
            CREATE TABLE definitions (definition_id INTEGER, namespace_id INTEGER);
            INSERT INTO definitions VALUES (1, 1), (2, 2);
            INSERT INTO jobs VALUES (101, 1, 2), (102, 1, 1), (103, 1, 3);
            """
        );

        Assert.Equal([101L, 103L], Named(db, "definition-namespace", "job_id"));
    }

    [Fact]
    public void No_stranded_work_exempts_a_system_job_only_when_no_worker_beat_past_its_reclaim_window()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Every instant is milliseconds and the window is 5000. Each job is in a namespace of its own, with one worker whose last
        // beat is the namespace's newest. Every lease lapsed at 10000, so a reclaim was due by 15000.
        // 1 sys, last beat 9500: the workers stopped before the lease lapsed, so none could reclaim it.
        // 2 sys, last beat 12000: a beat after the lapse, but before a recovery pass fell due.
        // 3 sys, last beat 15001: a beat after the window, so a pass ran and left it Executing.
        // 4 user, last beat 9500: a user job is never exempt.
        // 5 sys, no worker in its namespace: nothing ever beat.
        // 6 sys, lease live at 30000 and a beat at 20000: not lapsed yet, so no beat is past its window.
        // 7 user, lease live: a user job is never exempt.
        // 8 sys, last beat 15000 exactly: the window's own end is not past it.
        Execute(
            db,
            $"""
            CREATE TABLE jobs (job_id INTEGER, namespace_id INTEGER, definition_id INTEGER);
            CREATE TABLE definitions (definition_id INTEGER, definition_name TEXT);
            CREATE TABLE jobs_state (job_id INTEGER, job_status_code INTEGER, leased_by_worker_id INTEGER, lease_expires_at_utc INTEGER);
            CREATE TABLE workers (worker_id INTEGER, namespace_id INTEGER, last_seen_at_utc INTEGER);
            INSERT INTO definitions VALUES (1, 'sys.alerts'), (2, 'user.work');
            INSERT INTO jobs VALUES (1, 1, 1), (2, 2, 1), (3, 3, 1), (4, 4, 2), (5, 5, 1), (6, 6, 1), (7, 7, 2), (8, 8, 1);
            INSERT INTO jobs_state VALUES
                (1, {Executing}, 11, 10000), (2, {Executing}, 12, 10000), (3, {Executing}, 13, 10000), (4, {Executing}, 14, 10000),
                (5, {Executing}, 15, 10000), (6, {Executing}, 16, 30000), (7, {Executing}, 17, 30000), (8, {Executing}, 18, 10000);
            INSERT INTO workers VALUES (21, 1, 9500), (22, 2, 12000), (23, 3, 15001), (24, 4, 9500), (26, 6, 20000), (28, 8, 15000);
            """
        );

        Assert.Equal([3L, 4L, 7L], StrandedJobs(db, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void No_stranded_work_without_a_reported_window_exempts_only_a_job_no_worker_outlived()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // A trial whose workers reported no settings has a zero window: a beat after the lapse is a beat past it.
        Execute(
            db,
            $"""
            CREATE TABLE jobs (job_id INTEGER, namespace_id INTEGER, definition_id INTEGER);
            CREATE TABLE definitions (definition_id INTEGER, definition_name TEXT);
            CREATE TABLE jobs_state (job_id INTEGER, job_status_code INTEGER, leased_by_worker_id INTEGER, lease_expires_at_utc INTEGER);
            CREATE TABLE workers (worker_id INTEGER, namespace_id INTEGER, last_seen_at_utc INTEGER);
            INSERT INTO definitions VALUES (1, 'sys.alerts');
            INSERT INTO jobs VALUES (1, 1, 1), (2, 2, 1);
            INSERT INTO jobs_state VALUES (1, {Executing}, 11, 10000), (2, {Executing}, 12, 10000);
            INSERT INTO workers VALUES (21, 1, 10000), (22, 2, 10001);
            """
        );

        Assert.Equal([2L], StrandedJobs(db, TimeSpan.Zero));
    }

    [Fact]
    public void Reclaim_batch_names_a_namespace_instant_holding_more_orphaned_events_than_a_batch()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // Namespace 1 has a batch of 100 orphaned events at instant 5000, the most one call may write, and 101 at 6000: one call that took
        // too many. Namespace 2 has 100 at 6000, so counts of two namespaces never add. 150 job.failed events at 7000 and 150 notes at
        // 8000 are not orphaned events.
        Execute(
            db,
            $"""
            CREATE TABLE events (entity_code INTEGER, event_code INTEGER, namespace_id INTEGER, created_at_utc INTEGER);
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 150)
            INSERT INTO events
                SELECT {Job}, {Orphaned}, 1, 5000 FROM n WHERE i <= 100
                UNION ALL SELECT {Job}, {Orphaned}, 1, 6000 FROM n WHERE i <= 101
                UNION ALL SELECT {Job}, {Orphaned}, 2, 6000 FROM n WHERE i <= 100
                UNION ALL SELECT {Job}, {JobFailed}, 1, 7000 FROM n
                UNION ALL SELECT {Job}, {Note}, 1, 8000 FROM n;
            """
        );

        Assert.Equal([(1L, 6000L, 101L)], OrphanedAt(db, "pg"));
        Assert.Equal([(1L, 6000L, 101L)], OrphanedAt(db, "yugabyte"));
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
        command.CommandText = LedgerValidation.Render(Check("step-replay"), "", "sqlite", TimeSpan.Zero);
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
    public void Lane_order_flags_a_later_member_that_ended_before_the_earlier_one_even_without_notes()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // No job writes a note. In lane 1 the second member ended first; in lane 2 both ended in lane order.
        Execute(
            db,
            $"""
            CREATE TABLE jobs_state (job_id INTEGER, lane_id INTEGER, lane_position INTEGER);
            CREATE TABLE events (event_id INTEGER, entity_code INTEGER, entity_id INTEGER, event_code INTEGER, created_at_utc TEXT);
            INSERT INTO jobs_state VALUES (10, 1, 5), (20, 1, 6), (30, 2, 5), (40, 2, 6);
            INSERT INTO events VALUES
                (1, {Job}, 10, {Succeeded}, '2026-01-01T10:00:02.000Z'),
                (2, {Job}, 20, {Succeeded}, '2026-01-01T10:00:01.000Z'),
                (3, {Job}, 30, {Succeeded}, '2026-01-01T10:00:01.000Z'),
                (4, {Job}, 40, {Succeeded}, '2026-01-01T10:00:02.000Z');
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("lane-order");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal((10L, 20L), (reader.GetInt64(reader.GetOrdinal("earlier_job")), reader.GetInt64(reader.GetOrdinal("later_job"))));
        Assert.False(reader.Read());
    }

    [Fact]
    public void Wait_not_early_names_a_wait_that_ended_before_it_was_due()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        const byte timer = (byte)CheckpointKind.Timer;
        const byte signal = (byte)CheckpointKind.Signal;
        const byte consumed = (byte)CheckpointStatus.Consumed;
        const byte expired = (byte)CheckpointStatus.Expired;
        // 1 and 3 ended early. 2 ended on time and 4 at its due instant exactly; 5 is still waiting; a signal that arrived, 6, may end
        // its wait early; 7 never had a due instant.
        Execute(
            db,
            $"""
            CREATE TABLE checkpoints (job_id INTEGER, checkpoint_kind_code INTEGER, checkpoint_name TEXT, checkpoint_status_code INTEGER,
                due_at_utc INTEGER, modified_at_utc INTEGER);
            INSERT INTO checkpoints VALUES
                (1, {timer}, 'sleep', {consumed}, 5000, 4999), (2, {timer}, 'sleep', {consumed}, 5000, 5001),
                (3, {signal}, 'go', {expired}, 5000, 1000), (4, {signal}, 'go', {expired}, 5000, 5000),
                (5, {timer}, 'sleep', {(byte)CheckpointStatus.Pending}, 5000, 1000), (6, {signal}, 'go', {consumed}, 5000, 1000),
                (7, {timer}, 'sleep', {consumed}, NULL, 1000);
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("wait-not-early") + " ORDER BY c.job_id";
        using var reader = command.ExecuteReader();
        List<long> early = [];
        while (reader.Read())
        {
            early.Add(reader.GetInt64(reader.GetOrdinal("job_id")));
        }

        Assert.Equal([1L, 3L], early);
    }

    [Fact]
    public void Finish_recorded_names_a_finished_job_whose_last_attempt_left_no_ending()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        const byte audit = (byte)EventRecording.Audit;
        const byte succeeded = (byte)JobStatus.Succeeded;
        const byte failed = (byte)JobStatus.Failed;
        // 1 and 3 hold their ending. 2 has none, 4 only its first attempt's, 5 a success it did not land on. 6 records
        // failures alone, 7 is still running, and 8 was cancelled, so none of them owes one.
        Execute(
            db,
            $"""
            CREATE TABLE jobs (job_id INTEGER, event_recording_code INTEGER);
            CREATE TABLE jobs_state (job_id INTEGER, job_status_code INTEGER, execution_number INTEGER);
            CREATE TABLE events (entity_code INTEGER, entity_id INTEGER, event_code INTEGER, execution_number INTEGER);
            INSERT INTO jobs VALUES (1, {audit}), (2, {audit}), (3, {audit}), (4, {audit}), (5, {audit}),
                (6, {(byte)EventRecording.Failures}), (7, {audit}), (8, {audit});
            INSERT INTO jobs_state VALUES (1, {succeeded}, 1), (2, {succeeded}, 1), (3, {failed}, 2), (4, {succeeded}, 2), (5, {failed}, 1),
                (6, {succeeded}, 1), (7, {Executing}, 1), (8, {(byte)JobStatus.Cancelled}, 1);
            INSERT INTO events VALUES ({Job}, 1, {Succeeded}, 1), ({Job}, 3, {JobFailed}, 2), ({Job}, 4, {Succeeded}, 1),
                ({Job}, 5, {Succeeded}, 1);
            """
        );

        using var command = db.CreateCommand();
        command.CommandText = Check("finish-recorded") + " ORDER BY r.job_id";
        using var reader = command.ExecuteReader();
        List<long> silent = [];
        while (reader.Read())
        {
            silent.Add(reader.GetInt64(reader.GetOrdinal("job_id")));
        }

        Assert.Equal([2L, 4L, 5L], silent);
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
            var type = typeof(JobStatus).Assembly.GetType("Acta." + m.Groups[2].Value, throwOnError: true)!;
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

    private static List<(long Namespace, long Instant, long Orphaned)> OrphanedAt(SqliteConnection db, string provider)
    {
        using var command = db.CreateCommand();
        command.CommandText = LedgerValidation.Render(Check("reclaim-batch"), "", provider, TimeSpan.Zero);
        using var reader = command.ExecuteReader();
        List<(long, long, long)> instants = [];
        while (reader.Read())
        {
            instants.Add(
                (
                    reader.GetInt64(reader.GetOrdinal("namespace_id")),
                    reader.GetInt64(reader.GetOrdinal("created_at_utc")),
                    reader.GetInt64(reader.GetOrdinal("orphaned"))
                )
            );
        }

        return instants;
    }

    /// <summary>The <paramref name="column"/> of every row the check named <paramref name="name"/> returns, ascending.</summary>
    private static List<long> Named(SqliteConnection db, string name, string column)
    {
        using var command = db.CreateCommand();
        command.CommandText = Check(name);
        using var reader = command.ExecuteReader();
        List<long> ids = [];
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(reader.GetOrdinal(column)));
        }

        ids.Sort();
        return ids;
    }

    private static List<long> StrandedJobs(SqliteConnection db, TimeSpan window)
    {
        using var command = db.CreateCommand();
        command.CommandText = LedgerValidation.Render(Check("no-stranded-work"), "", "sqlite", window);
        using var reader = command.ExecuteReader();
        List<long> jobs = [];
        while (reader.Read())
        {
            jobs.Add(reader.GetInt64(reader.GetOrdinal("job_id")));
        }

        jobs.Sort();
        return jobs;
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
