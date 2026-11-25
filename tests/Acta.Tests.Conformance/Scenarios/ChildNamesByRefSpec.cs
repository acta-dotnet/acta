using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// The names that tie a parent to its children carry the children's refs and never a database id, so a tree could move
/// to another database with every stored name unchanged. The tree runs where job ids have thirteen digits, which no count,
/// status, execution number or date part reaches, so a stray id cannot pass for another number.
/// </summary>
[ConformanceSpec(
    "child-jobs.names-by-ref",
    "A tree's stored names carry refs, never job ids",
    Area = "ChildJobs",
    Contract = "No checkpoint name or value, key, or event text a parent and its children store holds the numeric id of a job in the tree."
)]
[Deploys("job-child-echo", "job-child-fail", "job-parent-of-tree", "job-parent-one")]
public sealed partial class ChildNamesByRefSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildNamesByRefSpec>>
{
    // Under 2^53, so a JSON reader that keeps numbers as doubles reads every planted id exactly.
    private const long PlantedJobId = 7_000_000_000_000;

    // The class's own schema keeps the planted identity from every other spec on the servers.
    protected override bool OwnSchema => true;

    [Fact(
        DisplayName = "A tree of called, mapped, grouped, failed and unnamed children stores no job id in any name, key, value or event text"
    )]
    public async Task A_tree_stores_no_job_id_in_any_text()
    {
        var ct = TestContext.Current.CancellationToken;
        await PlantJobIdsAsync(ct);
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-of-tree", JobPayload.None), ct);
        var unnamed = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(3)), ParentJobId: parent.JobId),
            ct
        );
        await TickUntilAsync(async () => await FinishedAsync(parent.JobId, ct) && await FinishedAsync(unnamed.JobId, ct), ct);

        var tree = await Db.From<JobEntity>().Where(j => j.Id == parent.JobId || j.LineageRootJobId == parent.JobId).ToListAsync(ct);
        var treeIds = tree.Select(j => j.Id).ToList();
        Assert.Equal(7, tree.Count);
        Assert.All(tree, j => Assert.True(j.Id >= PlantedJobId, $"job {j.Id} was not planted at {PlantedJobId} or past it"));

        var checkpoints = await Db.From<CheckpointEntity>().Where(c => treeIds.Contains(c.JobId)).ToListAsync(ct);
        var events = await Db.From<EventEntity>().Where(e => e.LineageRootJobId == parent.JobId).ToListAsync(ct);
        var texts = new List<(string Where, string Text)>();
        foreach (var c in checkpoints)
        {
            texts.Add(($"checkpoint name on {c.JobId}", c.CheckpointName));
            if (c.Value is { } value)
            {
                texts.Add(($"checkpoint {c.CheckpointName} value", Encoding.UTF8.GetString(value)));
            }
        }
        foreach (var j in tree)
        {
            texts.AddRange(
                new[] { j.IdempotencyKey, j.CorrelationKey, j.ConcurrencyKey }.OfType<string>().Select(k => ($"key of {j.Id}", k))
            );
        }
        foreach (var e in events)
        {
            texts.AddRange(
                new[] { e.EventMessage, e.Details is null ? null : Encoding.UTF8.GetString(e.Details) }
                    .OfType<string>()
                    .Select(t => ($"{e.EventCode} on {e.EntityId}", t))
            );
        }

        var strays = texts
            .Where(t => treeIds.Any(id => t.Text.Contains(id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
            .Select(t => $"{t.Where}: {t.Text}")
            .ToList();
        Assert.True(strays.Count == 0, "stored texts hold a job id:\n" + string.Join("\n", strays));

        // Every child, the unnamed one included, set its latch on the parent under its ref, with no id in the outcome.
        var latches = checkpoints.Where(c => c.JobId == parent.JobId && c.Kind == CheckpointKindCode.Child).ToList();
        Assert.Equal(
            tree.Where(j => j.ParentJobId == parent.JobId).Select(j => "sys.child." + j.JobRef.ToString("N")).Order(StringComparer.Ordinal),
            latches.Select(c => c.CheckpointName).Order(StringComparer.Ordinal)
        );
        Assert.All(latches, latch =>
        {
            var members = MemberNames(latch.Value!);
            Assert.Contains("status", members);
            Assert.Subset(new HashSet<string>(StringComparer.Ordinal) { "status", "executionNumber", "failureMessage" }, members);
        });
        Assert.Equal(2, checkpoints.Count(c => c.JobId == parent.JobId && WaitGroupName().IsMatch(c.CheckpointName)));
        Assert.Contains(tree, j => j.IdempotencyKey is { } key && MapChildName().IsMatch(key));
        Assert.Contains(events, e => e.EventMessage == $"Child {unnamed.JobRef} succeeded.");
    }

    [Fact(
        DisplayName = "On SQL Server a child's landing and its restart lock the latch under the name its parent's wait gives it, and the row keeps that name"
    )]
    public async Task On_SQL_Server_the_latch_lock_and_row_share_one_name()
    {
        Assert.SkipUnless(Db.Provider == DbProvider.SqlServer, "Only SQL Server locks a checkpoint by its name.");
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));
        var name = RaiseChildLatch.Name(child.JobRef);

        // An application lock compares names byte for byte, so each waits for the lock held under the wait's own name.
        var landing = await UnderLatchLockAsync(parent.JobId, name, "complete_executions", () => Runtime.RunOnceAsync(child.Id, ct), ct);
        Assert.Equal(RunOnceStatus.Completed, landing);
        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal((name, CheckpointStatusCode.Set), (latch.CheckpointName, latch.Status));

        var restart = await UnderLatchLockAsync(
            parent.JobId,
            name,
            "@latch_name",
            () => Jobs.RestartAsync(JobLookup.ById(child.Id), ct: ct),
            ct
        );
        Assert.Equal(ControlAction.Applied, restart.Action);
        latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal((name, CheckpointStatusCode.Pending), (latch.CheckpointName, latch.Status));
    }

    // Holds the latch's lock in a transaction of the spec's own until the act waits for it, then lets the act through.
    private async Task<T> UnderLatchLockAsync<T>(
        long parentId,
        string latchName,
        string sqlFragment,
        Func<Task<T>> act,
        CancellationToken ct
    )
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = holder;
            cmd.CommandText =
                "DECLARE @granted INT; EXEC @granted = sp_getapplock @Resource = @p_resource, @LockMode = 'Exclusive', "
                + "@LockOwner = 'Transaction'; SELECT @granted;";
            var resource = cmd.CreateParameter();
            resource.ParameterName = "@p_resource";
            resource.Value = $"{Db.Schema}.checkpoint:{parentId}:50:{latchName}";
            cmd.Parameters.Add(resource);
            Assert.Equal(0, Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
        }

        var acting = act();
        await LockWaitProbe.WaitAsync(Db, sqlFragment, LockWait.ApplicationLock, acting, holder, ct);
        await holder.CommitAsync(ct);
        return await acting;
    }

    private async Task<bool> FinishedAsync(long jobId, CancellationToken ct) =>
        (await Db.From<JobStateEntity>().Where(r => r.Id == jobId).SingleOrDefaultAsync(ct))!.Status.IsFinished;

    private static HashSet<string> MemberNames(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateObject().Select(p => p.Name)];
    }

    // Moves the jobs identity past the planted id once. On SQLite the class shares the run's file, so the run's later jobs
    // start past it too, which every spec reads from the database anyway.
    private Task PlantJobIdsAsync(CancellationToken ct) =>
        TestDdl.RunAsync(() =>
            Db.ExecuteRawAsync(
                Db.Provider switch
                {
                    DbProvider.Postgres => "SELECT setval(pg_get_serial_sequence('{schema}.jobs', 'job_id'), "
                        + $"GREATEST({PlantedJobId}, (SELECT COALESCE(MAX(job_id), 0) FROM {{schema}}.jobs)))",
                    DbProvider.SqlServer =>
                        $"IF IDENT_CURRENT('{{schema}}.jobs') < {PlantedJobId} DBCC CHECKIDENT ('{{schema}}.jobs', RESEED, {PlantedJobId})",
                    _ => "INSERT INTO sqlite_sequence (name, seq) SELECT '{schema}_jobs', 0 "
                        + "WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '{schema}_jobs'); "
                        + $"UPDATE sqlite_sequence SET seq = MAX(seq, {PlantedJobId}) WHERE name = '{{schema}}_jobs'",
                },
                ct
            )
        );

    [GeneratedRegex("^sys\\.wait-group\\.[0-9a-f]{32}$")]
    private static partial Regex WaitGroupName();

    [GeneratedRegex("^items/[0-9a-f]{32}$")]
    private static partial Regex MapChildName();
}
