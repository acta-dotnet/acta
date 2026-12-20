using Xunit;

namespace Acta.Verify.Tests;

public sealed class AttemptEvidenceTests
{
    [Fact]
    public void Orphan_totals_cannot_drop_or_double_count_a_sample_an_unseen_claim_or_a_system_slot()
    {
        Dictionary<string, Metric> metrics = new()
        {
            ["reclaimed_attempts"] = new(8, "attempts"),
            ["unsampled_orphans"] = new(1, "attempts"),
        };
        Dictionary<string, double> ledger = new() { ["orphaned_attempts"] = 11, ["system_orphans"] = 2 };
        Assert.True(AttemptEvidence.OrphanBalance(metrics, ledger).Passed);
        ledger["orphaned_attempts"]++;
        Assert.False(AttemptEvidence.OrphanBalance(metrics, ledger).Passed);
        ledger["orphaned_attempts"] -= 2;
        Assert.False(AttemptEvidence.OrphanBalance(metrics, ledger).Passed);
        ledger.Remove("system_orphans");
        Assert.False(AttemptEvidence.OrphanBalance(metrics, ledger).Passed);
    }

    [Fact]
    public async Task Reader_checks_the_right_subject_across_batches_and_rejects_malformed_failure_evidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-verify-attempts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await using var state = new OwnedProvider("sqlite", dir);
        try
        {
            await state.ProvisionAsync(Protocol.Plan("check", ["sqlite"], 1), false, ct);
            await using var db = await state.OpenAsync(ct);
            await using var command = db.CreateCommand();
            command.CommandText = $$"""
                CREATE TABLE {{state.Table("events")}} (
                    entity_code INTEGER, entity_id INTEGER, execution_number INTEGER, worker_id INTEGER,
                    event_code INTEGER, details_format_id INTEGER, details BLOB);
                CREATE TABLE {{state.Table("steps")}} (
                    job_id INTEGER, step_name TEXT, step_status_code INTEGER,
                    started_execution_number INTEGER, recorded_execution_number INTEGER);
                INSERT INTO {{state.Table("events")}} VALUES
                    (4,101,1,7,10,1,CAST('{"reason":"process-ended"}' AS BLOB)),
                    (4,101,1,7,15,0,NULL),
                    (1,101,1,7,10,1,NULL),
                    (4,101,2,8,13,1,CAST('{"step":"effect","reason":"step-interrupted"}' AS BLOB)),
                    (4,601,1,7,10,1,CAST('{"reason":"lease-expired"}' AS BLOB)),
                    (4,601,2,8,13,1,CAST('not json' AS BLOB));
                INSERT INTO {{state.Table("steps")}} VALUES (101,'effect',230,1,2), (101,'other',100,1,1), (601,'effect',230,1,2);
                """;
            await command.ExecuteNonQueryAsync(ct);
            var ids = Enumerable.Range(101, 501).Select(i => (long)i).Append(101);
            var evidence = await new DurableReader(state).AttemptEvidenceAsync(ids, ct);
            Assert.True(evidence.Account(First, Failed, 1).Passed);
            Assert.True(evidence.InterruptedEffect(Failed).Passed);
            var other = Failed with { JobId = 601 };
            Assert.True(evidence.Account(First with { JobId = 601 }, other, 2).Passed);
            Assert.False(evidence.InterruptedEffect(other).Passed);
        }
        finally
        {
            await state.DropAsync(CancellationToken.None);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    private static readonly SampledAttempt First = new(101, 1, 7);
    private static readonly AttemptEnding Orphan = new(101, 1, 7, EventCode.JobExecutionOrphaned, "lease-expired", null, null, null, null);
    private static readonly AttemptEnding Interrupted = new(
        101,
        2,
        8,
        EventCode.JobFailed,
        "step-interrupted",
        "effect",
        StepStatus.Interrupted,
        1,
        2
    );
    private static readonly DurableRow Failed = new(101, "charge-0", null, (int)JobStatus.Failed, null, 2, "verify", null, 0);

    [Fact]
    public void One_reclaimed_job_cannot_cover_a_missing_ending_on_the_same_kill()
    {
        var evidence = new AttemptEvidence([Orphan]);
        var other = Failed with { JobId = 102, Key = "charge-1" };
        var rows = new[] { Failed, other }.ToDictionary(r => r.JobId);
        List<Check> checks = [];
        var recovery = evidence.Reconcile([(5, First), (5, First with { JobId = 102 })], rows, checks);

        Assert.Equal(1, recovery.Kills);
        Assert.Equal(["charge-0"], recovery.Keys);
        var failure = Assert.Single(OutcomeCheck.SafetyFailures(checks, new HashSet<string>(), _ => true));
        Assert.Equal("kill-5/job-102/execution-1/worker-7", failure.Identity);
        Assert.Equal("attempt-ending", failure.Code);
    }

    [Fact]
    public void A_late_claim_still_owes_an_ending_and_cannot_earn_kill_coverage()
    {
        var rows = new[] { Failed }.ToDictionary(r => r.JobId);
        List<Check> checks = [];
        var result = new AttemptEvidence([Orphan, Interrupted]).Reconcile([], rows, checks);
        Assert.True(Assert.Single(checks).Passed);
        Assert.Equal(1, result.UnsampledOrphans);
        Assert.Equal(0, result.Unexplained);
        Assert.Equal(0, result.Kills);
        Assert.Empty(result.Keys);

        foreach (
            AttemptEnding[] wrong in new AttemptEnding[][]
            {
                [],
                [Orphan, Orphan],
                [Orphan with { WorkerId = 0 }],
                [Orphan with { Code = EventCode.JobExecutionSucceeded }],
            }
        )
        {
            checks.Clear();
            result = new AttemptEvidence(wrong).Reconcile([], rows, checks);
            Assert.False(Assert.Single(checks).Passed);
            Assert.Equal(1, result.Unexplained);
        }
    }

    [Fact]
    public void Every_lost_attempt_of_the_same_job_owes_its_own_orphan_event()
    {
        var second = Orphan with { WorkerId = 8, ExecutionNumber = 2, Reason = "process-ended" };
        var evidence = new AttemptEvidence([second, Orphan]);
        var row = Failed with { ExecutionNumber = 3 };
        var rows = new[] { row }.ToDictionary(r => r.JobId);
        List<Check> checks = [];
        var recovery = evidence.Reconcile([(1, First), (4, new(101, 2, 8)), (7, First)], rows, checks);

        Assert.Equal(2, recovery.Kills);
        Assert.Equal(2, recovery.Keys.Count);
        Assert.Equal("duplicate-sample", Assert.Single(checks, c => !c.Passed).Code);
    }

    [Fact]
    public void A_higher_counter_does_not_excuse_missing_duplicate_or_misattributed_evidence()
    {
        Assert.False(new AttemptEvidence([]).Account(First, Failed, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan, Orphan]).Account(First, Failed, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan with { ExecutionNumber = 2 }]).Account(First, Failed, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan with { WorkerId = 8 }]).Account(First, Failed, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan with { Reason = null }]).Account(First, Failed, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan]).Account(First, null, 1).Passed);
        Assert.False(new AttemptEvidence([Orphan]).Account(First, Failed with { ExecutionNumber = 1 }, 1).Passed);
    }

    [Fact]
    public void A_completion_in_flight_or_a_normal_retry_explains_a_sample_but_earns_no_reclaim()
    {
        var done = Orphan with { Code = EventCode.JobExecutionSucceeded, Reason = null };
        var retry = Orphan with { JobId = 102, Code = EventCode.JobExecutionFailed, Reason = "unhandled-exception" };
        var success = Failed with { Status = (int)JobStatus.Succeeded, ExecutionNumber = 1 };
        var rows = new[] { success, Failed with { JobId = 102 } }.ToDictionary(r => r.JobId);
        var evidence = new AttemptEvidence([done, retry]);
        List<Check> checks = [];
        var recovery = evidence.Reconcile([(1, First), (2, First with { JobId = 102 })], rows, checks);
        Assert.All(checks, c => Assert.True(c.Passed));
        Assert.Equal(2, recovery.Finished);
        Assert.Empty(recovery.Keys);
        Assert.Equal(0, recovery.Kills);
        Assert.False(evidence.Account(First, success, 1, requireReclaim: true).Passed);
        Assert.False(evidence.Account(First, Failed, 1).Passed);
        Assert.False(evidence.Account(First with { JobId = 102 }, rows[102], 2, requireReclaim: true).Passed);
    }

    [Fact]
    public void Interrupted_effect_requires_the_terminal_reason_step_and_its_original_orphaned_attempt()
    {
        Assert.True(new AttemptEvidence([Orphan, Interrupted]).InterruptedEffect(Failed).Passed);
        Assert.False(new AttemptEvidence([Interrupted]).InterruptedEffect(Failed).Passed);
        Assert.False(new AttemptEvidence([Orphan]).InterruptedEffect(Failed).Passed);
        Assert.False(new AttemptEvidence([Orphan, Interrupted, Interrupted]).InterruptedEffect(Failed).Passed);
        Assert.False(new AttemptEvidence([Orphan with { JobId = 102 }, Interrupted]).InterruptedEffect(Failed).Passed);
        Assert.False(
            new AttemptEvidence([Orphan with { Code = EventCode.JobExecutionFailed }, Interrupted]).InterruptedEffect(Failed).Passed
        );
        AttemptEnding[] invalid =
        [
            Interrupted with
            {
                Code = EventCode.JobExecutionFailed,
            },
            Interrupted with
            {
                WorkerId = 0,
            },
            Interrupted with
            {
                Reason = "unhandled-exception",
            },
            Interrupted with
            {
                Reason = "lease-expired",
            },
            Interrupted with
            {
                Reason = null,
            },
            Interrupted with
            {
                Step = "other",
            },
            Interrupted with
            {
                Step = null,
            },
            Interrupted with
            {
                EffectStatus = StepStatus.Failed,
            },
            Interrupted with
            {
                EffectStatus = null,
            },
            Interrupted with
            {
                ExecutionNumber = 3,
            },
            Interrupted with
            {
                Started = null,
            },
            Interrupted with
            {
                Recorded = null,
            },
            Interrupted with
            {
                Recorded = 1,
            },
            Interrupted with
            {
                Recorded = 3,
            },
        ];
        foreach (var wrong in invalid)
        {
            Assert.False(new AttemptEvidence([Orphan, wrong]).InterruptedEffect(Failed).Passed, wrong.ToString());
        }
    }

    [Fact]
    public void A_second_kill_can_land_after_the_effect_is_marked_interrupted()
    {
        var second = Orphan with { ExecutionNumber = 2, WorkerId = 8 };
        var terminal = Interrupted with { ExecutionNumber = 3, WorkerId = 9 };
        var evidence = new AttemptEvidence([Orphan, second, terminal]);
        Assert.True(evidence.InterruptedEffect(Failed with { ExecutionNumber = 3 }).Passed);
    }
}
