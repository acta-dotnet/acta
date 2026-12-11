using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// Conformance for the batch completion (<c>complete_executions</c>). Every job is claimed straight to Executing and
/// completed without running its handler.
/// </summary>
[ConformanceSpec(
    "execution.complete-executions",
    "A batch of completions lands what one completion per job lands",
    Area = "Execution",
    Contract = "A completion batch writes what one completion per job writes, sets a child's latch, hands a lane on, and touches no row it does not complete."
)]
[Deploys("add-numbers", "failures-audit-probe", "lane-step")]
public sealed class CompleteExecutionsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CompleteExecutionsSpec>>
{
    private const int LeaseTtl = 30;

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "Successes with different results and an exhausted failure land the same rows written alone as written together")]
    public async Task Batch_lands_the_rows_each_completion_lands_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        // A result with no bytes is still a result: both ways store a zero-length one.
        Func<ClaimedJob, CompleteExecutionsValues>[] shapes =
        [
            job => Plain(job) with { ResultFormatId = JobPayloadFormat.Json.Id, Result = "{\"sum\":3}"u8.ToArray() },
            job => Plain(job) with { ResultFormatId = JobPayloadFormat.Bytes.Id },
            // A second result after the empty one: each row must take its own bytes out of the batch.
            job => Plain(job) with { ResultFormatId = JobPayloadFormat.Json.Id, Result = "{\"sum\":41,\"carry\":true}"u8.ToArray() },
            job =>
                Plain(job) with
                {
                    Succeeded = false,
                    EventCode = EventCode.JobFailed,
                    Reason = EventReason.UnhandledException,
                    EventMessage = "boom",
                    FailureCount = 1,
                },
        ];

        List<(long Single, long Batched)> pairs = [];
        List<CompleteExecutionsValues> batch = [];
        foreach (var shape in shapes)
        {
            var single = await ExecutingAsync(AddNumbers(), workerId, ct);
            Assert.Equal(CompleteExecutionsAction.Completed, (await Execution.CompleteAsync(workerId, shape(single), ct)).Action);
            var batched = await ExecutingAsync(AddNumbers(), workerId, ct);
            batch.Add(shape(batched));
            pairs.Add((single.JobId, batched.JobId));
        }

        var answers = await CompleteAsync(workerId, batch, ct);

        Assert.Equal(batch.Count, answers.Count);
        Assert.All(answers.Values, row => Assert.Equal(CompleteExecutionsAction.Completed, row.Action));
        foreach (var (single, batched) in pairs)
        {
            Assert.Equal(await LandedAsync(single, ct), await LandedAsync(batched, ct));
        }
    }

    [Fact(DisplayName = "A child sets its latch on the parent and a lane head hands the lane on, in the same batch")]
    public async Task Child_and_lane_head_complete_in_one_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var parent = await Jobs.EnqueueAsync(AddNumbers(), ct);
        var child = await ExecutingAsync(AddNumbers() with { ParentJobId = parent.JobId }, workerId, ct);
        var lane = $"batch-{Guid.NewGuid():N}";
        var head = await ExecutingAsync(
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, "head")), Lane: lane),
            workerId,
            ct
        );
        var next = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, "next")), Lane: lane),
            ct
        );

        var answers = await CompleteAsync(workerId, [Plain(child), Plain(head)], ct);

        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Succeeded), Answer(answers, child));
        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Succeeded), Answer(answers, head));
        Assert.True(answers[head.JobId].LanePromoted);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(next.JobId, ct)).Status);
        var latchName = RaiseChildLatch.Name(child.JobRef.Value);
        var latch = await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == parent.JobId && c.CheckpointName == latchName)
            .SingleOrDefaultAsync(ct);
        Assert.Equal(CheckpointStatusCode.Set, latch?.Status);
    }

    [Fact(DisplayName = "Two batches that each land a child of a job the other completes both land, with no deadlock")]
    public async Task Batches_that_cross_parents_do_not_deadlock()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so two batches never hold rows together.");
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var first = await ExecutingAsync(AddNumbers(), workerId, ct);
        var second = await ExecutingAsync(AddNumbers(), workerId, ct);
        var firstChild = await ExecutingAsync(AddNumbers() with { ParentJobId = first.JobId }, workerId, ct);
        var secondChild = await ExecutingAsync(AddNumbers() with { ParentJobId = second.JobId }, workerId, ct);

        // The held row queues the batch that completes it ahead of the batch that needs it as a parent. A batch that
        // locked its own rows and then its parents would take the row and wait for one the other batch already holds.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", first.JobId, ct);
        var owning = CompleteAsync(workerId, [Plain(first), Plain(secondChild)], ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, owning, holder, ct);
        var crossing = CompleteAsync(workerId, [Plain(second), Plain(firstChild)], ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, sessions: 2, crossing, ct);
        await holder.CommitAsync(ct);

        var answers = (await owning).Concat(await crossing).ToDictionary();
        Assert.All([first, second, firstChild, secondChild], job =>
            Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Succeeded), Answer(answers, job))
        );
        foreach (var (parent, child) in new[] { (first, firstChild), (second, secondChild) })
        {
            var latchName = RaiseChildLatch.Name(child.JobRef.Value);
            var latch = await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == parent.JobId && c.CheckpointName == latchName)
                .SingleOrDefaultAsync(ct);
            Assert.Equal(CheckpointStatusCode.Set, latch?.Status);
        }
    }

    [Fact(DisplayName = "A row another worker leases is NotOwner, a terminal row AlreadyTerminal, and neither is touched")]
    public async Task Foreign_and_terminal_rows_are_answered_and_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        // Negative, so the abandoned lease never matches a real worker's id in the append-only test database.
        var foreign = await ExecutingAsync(AddNumbers(), -workerId, ct);
        var terminal = await ExecutingAsync(AddNumbers(), workerId, ct);
        Assert.Equal(CompleteExecutionsAction.Completed, (await Execution.CompleteAsync(workerId, Plain(terminal), ct)).Action);
        var before = (await StateAsync(foreign.JobId, ct), await StateAsync(terminal.JobId, ct));

        var answers = await CompleteAsync(workerId, [Plain(foreign), Plain(terminal)], ct);

        Assert.Equal((CompleteExecutionsAction.NotOwner, (byte?)JobStatusCode.Executing), Answer(answers, foreign));
        Assert.Equal((CompleteExecutionsAction.AlreadyTerminal, (byte?)JobStatusCode.Succeeded), Answer(answers, terminal));
        Assert.Equal(before, (await StateAsync(foreign.JobId, ct), await StateAsync(terminal.JobId, ct)));
    }

    [Fact(DisplayName = "A reclaimed attempt's late completion stores no result, and the attempt that replaced it stores its own")]
    public async Task Reclaimed_attempts_late_completion_stores_no_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var stale = await ExecutingAsync(AddNumbers(), workerId, ct);
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, stale.JobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct));
        await ChaosSpecHelpers.SetReadyAsync(Db, stale.JobId, ct);
        var current = await ClaimExecutingAsync(stale.JobId, workerId, ct);

        var late = await CompleteAsync(
            workerId,
            [Plain(stale) with { ResultFormatId = JobPayloadFormat.Json.Id, Result = "{\"sum\":1}"u8.ToArray() }],
            ct
        );

        Assert.NotEqual(CompleteExecutionsAction.Completed, late[stale.JobId].Action);
        Assert.Null(await Jobs.GetResultAsync(JobLookup.ById(stale.JobId), ct));

        var landed = await CompleteAsync(
            workerId,
            [Plain(current) with { ResultFormatId = JobPayloadFormat.Json.Id, Result = "{\"sum\":3}"u8.ToArray() }],
            ct
        );

        Assert.Equal(CompleteExecutionsAction.Completed, landed[current.JobId].Action);
        Assert.Equal(3, (await Jobs.GetResultAsync<AddNumbersResult>(JobLookup.ById(stale.JobId), ct)).Sum);
    }

    [Fact(DisplayName = "At the failures level a failed attempt is recorded, and a success only when it recovers from counted failures")]
    public async Task Failures_level_success_is_recorded_only_when_it_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var probe = new EnqueueJobRequest(TestNamespace, "failures-audit-probe", JobPayload.None);
        var quiet = await ExecutingAsync(probe, workerId, ct);
        var failing = await ExecutingAsync(probe, workerId, ct);

        // A retry within budget: the attempt failed, the job re-arms Ready now with one counted failure.
        var retry = Plain(failing) with
        {
            Succeeded = false,
            EventCode = EventCode.JobExecutionFailed,
            Reason = EventReason.UnhandledException,
            FailureCount = 1,
            RescheduleEventCode = EventCode.JobRescheduled,
            RescheduleDelaySeconds = 0,
        };
        var first = await CompleteAsync(workerId, [Plain(quiet), retry], ct);

        Assert.All(first.Values, row => Assert.Equal(CompleteExecutionsAction.Completed, row.Action));
        Assert.Equal(0, await CountEventsAsync(quiet.JobId, EventCode.JobExecutionSucceeded, ct));
        Assert.Equal(1, await CountEventsAsync(failing.JobId, EventCode.JobExecutionFailed, ct));

        // The job's failure count is the recovery test, read before this landing resets nothing.
        var retried = await ClaimExecutingAsync(failing.JobId, workerId, ct);
        var second = await CompleteAsync(workerId, [Plain(retried)], ct);

        Assert.Equal(CompleteExecutionsAction.Completed, Assert.Single(second.Values).Action);
        Assert.Equal(1, await CountEventsAsync(failing.JobId, EventCode.JobExecutionSucceeded, ct));
    }

    [Fact(DisplayName = "A wait that lands with no checkpoint to wait on lands Ready, and one with a pending checkpoint Suspended")]
    public async Task Wait_with_no_checkpoint_lands_ready()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var missing = await ExecutingAsync(AddNumbers(), workerId, ct);
        var armed = await ExecutingAsync(AddNumbers(), workerId, ct);
        var fence = new ExecutionFence(armed.JobId, armed.ExecutionNumber, workerId);
        await Services.GetRequiredService<SignalsOperations>().WaitJobSignalAsync(fence, CheckpointKindCode.Signal, "go", null, null, ct);

        // Only a raise that finds the checkpoint Pending releases a suspended job, so a job must never land Suspended
        // on a checkpoint that is not there: no raise could release it.
        var answers = await CompleteAsync(workerId, [Waiting(missing), Waiting(armed)], ct);

        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Ready), Answer(answers, missing));
        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Suspended), Answer(answers, armed));
        Assert.NotNull((await ReadJobAsync(missing.JobId, ct)).NextRunAtUtc);
    }

    [Fact(DisplayName = "A wait on a non-ASCII UTF-8 signal name matches its pending checkpoint without mangling")]
    public async Task Wait_on_non_ascii_signal_name_matches_pending_checkpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerId = await WorkerIdAsync(ct);
        var armed = await ExecutingAsync(AddNumbers(), workerId, ct);
        const string signalName = "signal-caf\u00e9-\u65e5\u672c\u8a9e";

        // Seed the pending checkpoint directly with UTF-8/NVARCHAR fidelity so SQL Server tests the TVP cast path
        // without client-codepage VarChar truncation on non-Latin characters.
        await using (var conn = await Db.OpenConnectionAsync(ct))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = Db.Provider switch
            {
                DbProvider.SqlServer =>
                    $"INSERT INTO {Db.Qualify("checkpoints")} (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, created_at_utc, modified_at_utc, version) "
                        + $"VALUES ({armed.JobId}, {(byte)CheckpointKindCode.Signal}, CAST(N'{signalName}' COLLATE Latin1_General_100_BIN2_UTF8 AS VARCHAR(128)), {(byte)CheckpointStatusCode.Pending}, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), 0)",
                DbProvider.Postgres =>
                    $"INSERT INTO {Db.Qualify("checkpoints")} (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, created_at_utc, modified_at_utc, version) "
                        + $"VALUES ({armed.JobId}, {(byte)CheckpointKindCode.Signal}, '{signalName}', {(byte)CheckpointStatusCode.Pending}, 0, now(), now(), 0)",
                _ =>
                    $"INSERT INTO {Db.Qualify("checkpoints")} (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, created_at_utc, modified_at_utc, version) "
                        + $"VALUES ({armed.JobId}, {(byte)CheckpointKindCode.Signal}, '{signalName}', {(byte)CheckpointStatusCode.Pending}, 0, 1, 1, 0)",
            };
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var answers = await CompleteAsync(workerId, [Waiting(armed, signalName)], ct);

        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatusCode.Suspended), Answer(answers, armed));
    }

    // The landing of an attempt that suspended on a named signal.
    private static CompleteExecutionsValues Waiting(ClaimedJob job, string signalName = "go") =>
        Plain(job) with
        {
            EventCode = EventCode.JobExecutionYielded,
            RescheduleEventCode = EventCode.JobSuspended,
            WaitSignalName = signalName,
        };

    private EnqueueJobRequest AddNumbers() => new(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)));

    // A success with no result, the shape each fact varies.
    private static CompleteExecutionsValues Plain(ClaimedJob job) =>
        new(job, true, JobPayloadFormat.None.Id, ReadOnlyMemory<byte>.Empty, EventCode.JobExecutionSucceeded, null, null, 5, null, 3600);

    private async Task<Dictionary<long, CompleteExecutionsRow>> CompleteAsync(
        int workerId,
        IReadOnlyList<CompleteExecutionsValues> batch,
        CancellationToken ct
    ) => (await Execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(workerId, batch), ct)).Rows.ToDictionary(r => r.JobId);

    private static (CompleteExecutionsAction, byte?) Answer(Dictionary<long, CompleteExecutionsRow> answers, ClaimedJob job) =>
        (answers[job.JobId].Action, answers[job.JobId].FinalJobStatusCode);

    private async Task<int> WorkerIdAsync(CancellationToken ct)
    {
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        return Assert.IsType<WorkerEntity>(await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct)).Id;
    }

    private async Task<ClaimedJob> ExecutingAsync(EnqueueJobRequest request, int workerId, CancellationToken ct) =>
        await ClaimExecutingAsync((await Jobs.EnqueueAsync(request, ct)).JobId, workerId, ct);

    private async Task<ClaimedJob> ClaimExecutingAsync(long jobId, int workerId, CancellationToken ct) =>
        Assert.Single(await Execution.ClaimJobAsync(Runtime.RegisteredNamespaceIds[TestNamespace], workerId, LeaseTtl, jobId, ct));

    // A row is untouched while its version and its attempt events stay as they were.
    private async Task<(long Version, int Finished)> StateAsync(long jobId, CancellationToken ct) =>
        ((await ReadJobAsync(jobId, ct)).Version, (await AttemptEventsAsync(jobId, ct)).Count);

    // The job's attempt endings.
    private async Task<IReadOnlyList<EventEntity>> AttemptEventsAsync(long jobId, CancellationToken ct) =>
        [
            .. (await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId).ToListAsync(ct)).Where(e =>
                e.EventCode
                    is EventCode.JobExecutionSucceeded
                        or EventCode.JobExecutionFailed
                        or EventCode.JobExecutionOrphaned
                        or EventCode.JobExecutionYielded
                        or EventCode.JobFailed
            ),
        ];

    // What a completion lands, compared between the two ways: the instants differ, so retention and the wait compare as set.
    private async Task<object> LandedAsync(long jobId, CancellationToken ct)
    {
        var job = await ReadJobAsync(jobId, ct);
        var runtime = Assert.IsType<JobStateEntity>(await Db.From<JobStateEntity>().Where(r => r.Id == jobId).SingleOrDefaultAsync(ct));
        var finished = Assert.Single(await AttemptEventsAsync(jobId, ct));
        return (
            job.Status,
            job.FailureCount,
            job.LeasedByWorkerId,
            job.LeaseExpiresAtUtc,
            job.RetentionUntilUtc is not null,
            runtime.ResultFormatId,
            runtime.Result is null ? null : Convert.ToBase64String(runtime.Result),
            (finished.EventCode, finished.WorkerId, finished.ExecutionNumber),
            (
                finished.DurationMs,
                finished.WaitMs is not null,
                finished.EventMessage,
                finished.Details is null ? null : Convert.ToBase64String(finished.Details)
            )
        );
    }
}
