using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Acta.Verify;

/// <summary>A job's durable row; <c>Modified</c> is its last state change in database ticks.</summary>
internal sealed record DurableRow(
    long JobId,
    string Key,
    long? ParentJobId,
    int Status,
    string? Result,
    long ExecutionNumber,
    string JobNamespace,
    long? LineageRootJobId,
    long Modified
);

/// <summary>
/// A database instant, in 100-nanosecond database ticks, paired with the stopwatch tick at the midpoint of the round trip
/// that read it; the pairing is exact to within half that round trip.
/// </summary>
internal sealed record DatabaseClock(long Ticks, long DatabaseTicks, long RoundTripTicks)
{
    /// <summary>
    /// The stopwatch tick of a database instant. The product is 128-bit: at a 1 GHz stopwatch a 64-bit one overflows
    /// once the instant is some fifteen minutes from the pairing.
    /// </summary>
    public long ToStopwatch(long databaseTicks) =>
        Ticks + (long)((Int128)(databaseTicks - DatabaseTicks) * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
}

internal sealed class DurableReader(OwnedProvider provider)
{
    private const int Page = 10_000;

    /// <summary>The predicates of the claim and in-flight partial indexes: ready or timed, and executing.</summary>
    private static readonly string[] IndexedLiveStates =
    [
        "cs.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */) AND cs.next_run_at_utc IS NOT NULL",
        "cs.job_status_code = 50 /* JobStatus.Executing */ AND cs.leased_by_worker_id IS NOT NULL",
    ];

    private string Table(string name) => provider.Table(name);

    /// <summary>
    /// Every non-system job in the trial schema, or those of <paramref name="ids"/>, read in primary-key pages.
    /// </summary>
    public async Task<List<DurableRow>> ReadAsync(IReadOnlyCollection<long>? ids, CancellationToken ct)
    {
        List<DurableRow> rows = [];
        if (ids is { Count: 0 })
        {
            return rows;
        }
        await foreach (var page in PagesAsync(false, false, ids, ct))
        {
            rows.AddRange(page);
        }
        return rows;
    }

    /// <summary>
    /// Every non-system root (optionally excluding seeded background rows), a primary-key page at a time, so a caller
    /// holds one page of rows however large the trial.
    /// </summary>
    public IAsyncEnumerable<List<DurableRow>> RootPagesAsync(CancellationToken ct, bool excludeBackground = false) =>
        PagesAsync(true, excludeBackground, null, ct);

    /// <summary>
    /// The descendants of the trial's non-system jobs, those that succeeded, their committed steps, and the rows their
    /// handlers' writes left, in one round trip.
    /// </summary>
    public async Task<TreeTotals> TreeTotalsAsync(CancellationToken ct, bool excludeBackground = false)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var jobs = Table("jobs");
        var states = Table("jobs_state");
        var definitions = Table("definitions");
        var steps = Table("steps");
        var checkpoints = Table("checkpoints");
        var alerts = Table("alerts");
        var stepRootJoin = excludeBackground ? $"LEFT JOIN {jobs} sroot ON sroot.job_id = COALESCE(sj.lineage_root_job_id, sj.job_id)" : "";
        var stepBackgroundFilter = excludeBackground
            ? " AND (sroot.idempotency_key IS NULL OR sroot.idempotency_key NOT LIKE 'history-%')"
            : "";
        var childRootJoin = excludeBackground ? $"LEFT JOIN {jobs} root ON root.job_id = j.lineage_root_job_id" : "";
        var childBackgroundFilter = excludeBackground
            ? " AND (root.idempotency_key IS NULL OR root.idempotency_key NOT LIKE 'history-%')"
            : "";
        command.CommandText = $"""
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN r.job_status_code = 100 /* JobStatus.Succeeded */ THEN 1 ELSE 0 END), 0),
                   (SELECT COUNT(*) FROM {steps} s JOIN {jobs} sj ON sj.job_id = s.job_id JOIN {definitions} sd ON sd.definition_id = sj.definition_id {stepRootJoin}
                    WHERE sd.definition_name NOT LIKE 'sys.%' AND s.step_status_code = 100 /* StepStatus.Succeeded */{stepBackgroundFilter}),
                   (SELECT COUNT(*) FROM {checkpoints} c JOIN {jobs} cj ON cj.job_id = c.job_id JOIN {definitions} cd ON cd.definition_id = cj.definition_id
                    WHERE cd.definition_name NOT LIKE 'sys.%' AND c.checkpoint_kind_code = 10 /* CheckpointKind.Variable */ AND c.checkpoint_name NOT LIKE 'sys.%'),
                   (SELECT COUNT(*) FROM {checkpoints} c JOIN {jobs} cj ON cj.job_id = c.job_id JOIN {definitions} cd ON cd.definition_id = cj.definition_id
                    WHERE cd.definition_name NOT LIKE 'sys.%' AND c.checkpoint_kind_code = 40 /* CheckpointKind.Progress */),
                   (SELECT COUNT(*) FROM {Table("events")} e WHERE e.event_code = 15 /* EventCode.JobNoteRecorded */),
                   (SELECT COUNT(*) FROM {alerts} a WHERE a.alert_kind_code = 40 /* AlertKind.Manual */ AND a.resolved_at_utc IS NOT NULL),
                   (SELECT COUNT(*) FROM {alerts} a WHERE a.alert_kind_code = 40 /* AlertKind.Manual */ AND a.resolved_at_utc IS NULL),
                   (SELECT COUNT(*) FROM {Table(
                "locks"
            )} l WHERE l.lock_kind_code IN (10 /* LockKind.Lock */, 20 /* LockKind.Concurrency */))
            FROM {jobs} j JOIN {definitions} d ON d.definition_id = j.definition_id LEFT JOIN {states} r ON r.job_id = j.job_id {childRootJoin}
            WHERE j.parent_job_id IS NOT NULL AND d.definition_name NOT LIKE 'sys.%'{childBackgroundFilter}
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(Count(0), Count(1), Count(2), Count(3), Count(4), Count(5), Count(6), Count(7), Count(8));

        long Count(int ordinal) => Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private async IAsyncEnumerable<List<DurableRow>> PagesAsync(
        bool rootsOnly,
        bool excludeBackground,
        IReadOnlyCollection<long>? ids,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var c = await provider.OpenAsync(ct);
        long? after = null;
        while (true)
        {
            var page = await PageAsync(c, after, rootsOnly, excludeBackground, ids, ct);
            if (page.Count > 0)
            {
                yield return page;
            }
            if (page.Count < Page)
            {
                yield break;
            }
            after = page[^1].JobId;
        }
    }

    private async Task<List<DurableRow>> PageAsync(
        DbConnection c,
        long? after,
        bool rootsOnly,
        bool excludeBackground,
        IReadOnlyCollection<long>? ids,
        CancellationToken ct
    )
    {
        await using var command = c.CreateCommand();
        List<string> predicates = ["d.definition_name NOT LIKE 'sys.%'"];
        if (after is { } cursor)
        {
            // The bound is stated for both tables: joined on the key alone, PostgreSQL may merge the two and scan
            // jobs_state from its first row for every page.
            var bound = Add(command, "@after", cursor);
            predicates.Add($"j.job_id > {bound} AND r.job_id > {bound}");
        }
        if (rootsOnly)
        {
            predicates.Add("j.parent_job_id IS NULL");
        }
        if (excludeBackground)
        {
            predicates.Add("(j.idempotency_key IS NULL OR j.idempotency_key NOT LIKE 'history-%')");
        }
        if (ids is not null)
        {
            var names = ids.Select((id, i) => Add(command, $"@id{i}", id)).ToArray();
            predicates.Add($"j.job_id IN ({string.Join(',', names)})");
        }
        var where = string.Join(" AND ", predicates);
        command.CommandText =
            $"SELECT {(provider.Provider == "mssql" ? $"TOP ({Page})" : "")} j.job_id, j.idempotency_key, j.parent_job_id, r.job_status_code, r.result, r.execution_number, n.namespace_name, j.lineage_root_job_id, r.modified_at_utc FROM {Table("jobs")} j JOIN {Table("jobs_state")} r ON r.job_id=j.job_id JOIN {Table("namespaces")} n ON n.namespace_id=j.namespace_id JOIN {Table("definitions")} d ON d.definition_id=j.definition_id WHERE {where} ORDER BY j.job_id {(provider.Provider != "mssql" ? $"LIMIT {Page}" : "")}";
        List<DurableRow> rows = new(Page);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var jobId = reader.GetInt64(0);
            rows.Add(
                new(
                    jobId,
                    reader.IsDBNull(1) ? $"unkeyed-{jobId}" : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    // A status is a tinyint on SQL Server and a smallint elsewhere.
                    Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                    reader.IsDBNull(4) ? null : Decode((byte[])reader.GetValue(4)),
                    reader.GetInt64(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7),
                    DatabaseTicks(reader.GetValue(8))
                )
            );
        }
        return rows;
    }

    /// <summary>The steps of every workload job in the trial schema, or of <paramref name="ids"/>.</summary>
    public async Task<StepObservation[]> StepsAsync(IReadOnlyCollection<long>? ids, CancellationToken ct)
    {
        if (ids is { Count: 0 })
        {
            return [];
        }
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var filter = ids is null ? "" : $" AND s.job_id IN ({string.Join(',', ids.Select((id, i) => Add(command, $"@step{i}", id)))})";
        command.CommandText =
            $"SELECT s.job_id, s.step_name, s.step_status_code, s.result, s.modified_at_utc FROM {Table("steps")} s JOIN {Table("jobs")} j ON j.job_id=s.job_id JOIN {Table("definitions")} d ON d.definition_id=j.definition_id WHERE d.definition_name NOT LIKE 'sys.%'{filter}";
        List<StepObservation> result = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var status = Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture);
            result.Add(
                new(
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    reader.GetString(1),
                    status,
                    status == 100
                        ? reader.IsDBNull(3)
                            ? "void"
                            : Decode((byte[])reader.GetValue(3))
                        : "uncommitted",
                    DatabaseTicks(reader.GetValue(4))
                )
            );
        }
        return [.. result];
    }

    public async Task<ObservedOutcome[]> OutcomesAsync(CancellationToken ct) =>
        Outcomes(await ReadAsync(null, ct), await StepsAsync(null, ct));

    /// <summary>The non-system leases held by an owned process just before a kill.</summary>
    public async Task<List<SampledAttempt>> RunningAttemptsAsync(int pid, CancellationToken ct)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"""
            SELECT r.job_id, r.execution_number, w.worker_id
            FROM {Table("jobs_state")} r
            JOIN {Table("workers")} w ON w.worker_id = r.leased_by_worker_id
            JOIN {Table("jobs")} j ON j.job_id = r.job_id
            JOIN {Table("definitions")} d ON d.definition_id = j.definition_id
            WHERE w.process_id = {pid} AND r.job_status_code = 50 /* JobStatus.Executing */
              AND d.definition_name NOT LIKE 'sys.%'
            """;
        List<SampledAttempt> jobs = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            jobs.Add(
                new(
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture)
                )
            );
        }
        return jobs;
    }

    /// <summary>The attempt endings recorded for these jobs, a job failure with its effect step. A job may lose several attempts.</summary>
    public async Task<AttemptEvidence> AttemptEvidenceAsync(IEnumerable<long> jobIds, CancellationToken ct)
    {
        List<AttemptEnding> endings = [];
        await using var connection = await provider.OpenAsync(ct);
        // Stay below every provider's parameter limit.
        foreach (var batch in jobIds.Distinct().Chunk(500))
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            var ids = batch.Select((id, i) => Add(command, $"@id{i}", id));
            command.CommandText = $"""
                SELECT e.entity_id, e.execution_number, e.worker_id, e.event_code, e.details_format_id, e.details,
                       s.step_status_code, s.started_execution_number, s.recorded_execution_number
                FROM {Table("events")} e
                LEFT JOIN {Table("steps")} s ON e.event_code = 13 /* EventCode.JobFailed */
                    AND s.job_id = e.entity_id AND s.step_name = 'effect'
                WHERE e.entity_code = 4 /* EntityKind.Job */ AND e.entity_id IN ({string.Join(',', ids)})
                  AND e.execution_number IS NOT NULL AND e.event_code IN (
                      9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */,
                      11 /* EventCode.JobExecutionSucceeded */, 12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */)
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var code = (EventCode)Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture);
                var format = Convert.ToByte(reader.GetValue(4), CultureInfo.InvariantCulture);
                var details = reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5);
                endings.Add(
                    new(
                        reader.GetInt64(0),
                        reader.GetInt64(1),
                        Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                        code,
                        EventDetails.Read(format, details, "reason"),
                        code == EventCode.JobFailed ? EventDetails.Read(format, details, "step") : null,
                        reader.IsDBNull(6) ? null : (StepStatus)Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
                        reader.IsDBNull(7) ? null : reader.GetInt64(7),
                        reader.IsDBNull(8) ? null : reader.GetInt64(8)
                    )
                );
            }
        }
        return new(endings);
    }

    /// <summary>The logical outcome of each row: its key path from its root, status, result, parent, and committed steps.</summary>
    public static ObservedOutcome[] Outcomes(IReadOnlyList<DurableRow> rows, IEnumerable<StepObservation> steps)
    {
        var byId = rows.ToDictionary(r => r.JobId);
        var committedSteps = steps.ToLookup(s => s.JobId);
        var outcomes = new List<ObservedOutcome>();
        foreach (var row in rows)
        {
            outcomes.Add(
                new(
                    Key(row),
                    Status(row.Status),
                    row.Result,
                    row.ParentJobId is { } p && byId.TryGetValue(p, out var parent) ? Key(parent) : null,
                    [.. committedSteps[row.JobId].Select(s => s.Name + "=" + s.Result)],
                    row.JobNamespace
                )
            );
        }
        return [.. outcomes];

        string Key(DurableRow row)
        {
            if (row.ParentJobId is null)
                return row.Key;
            List<string> path = [row.Key];
            HashSet<long> ancestors = [row.JobId];
            var current = row;
            while (current.ParentJobId is { } parentId)
            {
                if (!byId.TryGetValue(parentId, out var parent))
                    return $"invalid-parent-{row.JobId}";
                if (!ancestors.Add(parent.JobId))
                    return $"invalid-cycle-{row.JobId}";
                path.Add(parent.Key);
                current = parent;
            }
            path.Reverse();
            return string.Join('/', path);
        }
    }

    /// <summary>
    /// Pairs the database clock with the stopwatch: of a few reads of the database's current instant, the one with the
    /// shortest round trip, against that round trip's midpoint.
    /// </summary>
    public async Task<DatabaseClock> ClockAsync(CancellationToken ct)
    {
        await using var connection = await provider.OpenAsync(ct);
        DatabaseClock? best = null;
        for (var i = 0; i < 9; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = provider.Provider switch
            {
                "sqlite" => "SELECT CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)",
                "mssql" => "SELECT SYSUTCDATETIME()",
                _ => "SELECT clock_timestamp()",
            };
            var sent = Stopwatch.GetTimestamp();
            var instant = DatabaseTicks(await command.ExecuteScalarAsync(ct));
            var received = Stopwatch.GetTimestamp();
            if (best is null || received - sent < best.RoundTripTicks)
            {
                best = new(sent + (received - sent) / 2, instant, received - sent);
            }
        }
        return best!;
    }

    /// <summary>
    /// Unfinished non-system roots in the trial schema (optionally excluding seeded background rows).
    /// </summary>
    public async Task<long> UnfinishedRootsAsync(CancellationToken ct, bool excludeBackground = false)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var backgroundFilter = excludeBackground ? " AND (j.idempotency_key IS NULL OR j.idempotency_key NOT LIKE 'history-%')" : "";
        command.CommandText =
            $"SELECT COUNT(*) FROM {Table("jobs")} j JOIN {Table("jobs_state")} r ON r.job_id=j.job_id JOIN {Table("definitions")} d ON d.definition_id=j.definition_id WHERE j.parent_job_id IS NULL AND r.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) AND d.definition_name NOT LIKE 'sys.%'{backgroundFilter}";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A failed check for each descendant still live under a terminal root, skipping those already in
    /// <paramref name="reported"/>. A root waits for its descendants, so the violation is visible only while the
    /// descendant runs: a final read misses it once the descendant finishes too.
    /// </summary>
    public async Task<Check[]> LiveChildChecksAsync(HashSet<long> reported, CancellationToken ct, bool excludeBackground = false) =>
        [
            .. (await LiveDescendantsAsync(excludeBackground, ct))
                .Where(d => reported.Add(d.Descendant))
                .Select(d => new Check(
                    "terminal-parent-live-child",
                    d.RootKey,
                    false,
                    $"Root job {d.Root} reached a terminal outcome while its descendant job {d.Descendant} was not terminal."
                )),
        ];

    /// <summary>
    /// Ready, timed or executing descendants whose root is already terminal, with that root's id and key, read in one
    /// statement through the claim and in-flight partial indexes.
    /// </summary>
    private async Task<List<(long Root, string RootKey, long Descendant)>> LiveDescendantsAsync(
        bool excludeBackground,
        CancellationToken ct
    )
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var backgroundFilter = excludeBackground ? " AND (r.idempotency_key IS NULL OR r.idempotency_key NOT LIKE 'history-%')" : "";
        command.CommandText = string.Join(
            " UNION ALL ",
            IndexedLiveStates.Select(state =>
                $"SELECT r.job_id, r.idempotency_key, c.job_id FROM {Table("jobs_state")} cs JOIN {Table("jobs")} c ON c.job_id = cs.job_id JOIN {Table("jobs_state")} rs ON rs.job_id = c.lineage_root_job_id JOIN {Table("jobs")} r ON r.job_id = rs.job_id WHERE {state} AND c.parent_job_id IS NOT NULL AND rs.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */){backgroundFilter}"
            )
        );
        List<(long, string, long)> found = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var root = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            found.Add(
                (
                    root,
                    reader.IsDBNull(1) ? $"unkeyed-{root}" : reader.GetString(1),
                    Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)
                )
            );
        }
        return found;
    }

    /// <summary>The job ids of every system definition (<c>sys.%</c>) currently in the trial schema.</summary>
    public async Task<long[]> SystemJobIdsAsync(CancellationToken ct)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT j.job_id FROM {Table("jobs")} j JOIN {Table("definitions")} d ON d.definition_id = j.definition_id WHERE d.definition_name LIKE 'sys.%'";
        List<long> ids = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }
        return [.. ids];
    }

    /// <summary>
    /// Ready or timed and executing jobs outside <paramref name="excludedJobIds"/>, read from the claim and in-flight
    /// partial indexes, which shrink as a drain proceeds. One statement reads both, so a job moving from one to the
    /// other counts once.
    /// </summary>
    public async Task<long> RemainingCountAsync(IReadOnlyCollection<long> excludedJobIds, CancellationToken ct)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var exclude =
            excludedJobIds.Count == 0
                ? ""
                : $" AND job_id NOT IN ({string.Join(',', excludedJobIds.Select((id, i) => Add(command, $"@e{i}", id)))})";
        command.CommandText = $"""
            SELECT (SELECT COUNT(*) FROM {Table("jobs_state")}
                    WHERE job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */) AND next_run_at_utc IS NOT NULL{exclude})
                 + (SELECT COUNT(*) FROM {Table("jobs_state")}
                    WHERE job_status_code = 50 /* JobStatus.Executing */ AND leased_by_worker_id IS NOT NULL{exclude})
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>Every non-system job currently stored in the trial schema.</summary>
    public async Task<long> NonSystemJobCountAsync(CancellationToken ct)
    {
        await using var connection = await provider.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM {Table("jobs")} j JOIN {Table("definitions")} d ON d.definition_id = j.definition_id WHERE d.definition_name NOT LIKE 'sys.%'";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public static string Status(int status) => ((JobStatus)status).ToString();

    /// <summary>A stored instant in 100-nanosecond ticks: SQLite stores epoch milliseconds, the servers return a DateTime.</summary>
    private static long DatabaseTicks(object? value) =>
        value is DateTime instant ? instant.Ticks : Convert.ToInt64(value, CultureInfo.InvariantCulture) * TimeSpan.TicksPerMillisecond;

    private static string Decode(byte[] value)
    {
        var text = Encoding.UTF8.GetString(value);
        return text.StartsWith('"') ? JsonSerializer.Deserialize(text, WorkJson.Default.String) ?? "" : text;
    }

    private static string Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return name;
    }
}
