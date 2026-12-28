using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the jobs CLI runner: each verb maps to the matching IJobs call, exit codes
/// follow the applied/rejected/not-found bands, a bare integer target is an idempotency key, and
/// debug claims exactly the targeted job and runs it in-process through the normal pipeline.
/// </summary>
[ConformanceSpec(
    "cli.control-surface",
    "CLI verbs map onto IJobs and debug runs the targeted job in-process",
    Area = "Control",
    Contract = "CLI verbs apply the matching IJobs control or read with banded exit codes and debug claims only the targeted job for an in-process run."
)]
[Deploys("add-numbers", "lane-step", "flaky-recover", "job-throw-not-implemented", "job-step-fail-uncounted")]
public sealed class CliControlSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CliControlSpec>>
{
    // A fact holds the job's state row until the debug verb has skipped it, which would stall any spec that scans jobs_state.
    protected override bool OwnSchema => true;

    protected override bool RunAsWorker => true;

    [Fact(DisplayName = "Pause and resume verbs map to IJobs, exit zero, and apply the transitions")]
    public async Task Pause_resume_round_trip_exits_zero_and_transitions()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-pause"), ct);
        var runner = CreateRunner(out var output);

        var pauseExit = await runner.RunAsync(Parse($"pause {enqueued.JobRef} --reason hold"), ct);
        Assert.Equal(0, pauseExit);
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
        Assert.Contains("status: paused", output.ToString());

        var resumeExit = await runner.RunAsync(Parse($"resume {enqueued.JobRef}"), ct);
        Assert.Equal(0, resumeExit);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Cancel and restart verbs map to IJobs and apply the transitions")]
    public async Task Cancel_applies_and_restart_revives()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-cancel"), ct);
        var runner = CreateRunner(out _);

        Assert.Equal(0, await runner.RunAsync(Parse($"cancel {enqueued.JobRef} --reason done"), ct));
        Assert.Equal(JobStatus.Cancelled, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);

        Assert.Equal(0, await runner.RunAsync(Parse($"restart {enqueued.JobRef}"), ct));
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Exit codes follow action bands: illegal move exits one, missing job exits two")]
    public async Task Illegal_resume_exits_one_missing_job_exits_two()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-bands"), ct);
        var runner = CreateRunner(out _);

        // Ready job: resume is Rejected.
        Assert.Equal(1, await runner.RunAsync(Parse($"resume {enqueued.JobRef}"), ct));
        Assert.Equal(2, await runner.RunAsync(Parse($"cancel {JobRef.New()}"), ct));
        Assert.Equal(2, await runner.RunAsync(Parse($"info id:{long.MaxValue}"), ct));
    }

    [Fact(DisplayName = "A bare integer target is an idempotency key and a control refuses an internal id")]
    public async Task A_bare_integer_is_a_idempotency_key_and_a_control_refuses_an_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var byId = await EnqueueJobAsync(Unique("cli-integer"), ct);
        var byKey = await EnqueueJobAsync($"{byId.JobId}", ct);
        var runner = CreateRunner(out _);

        Assert.Equal(0, await runner.RunAsync(Parse($"pause {byId.JobId} --ns {TestNamespace}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(byKey, ct))?.Status);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(byId, ct))?.Status);

        Assert.Equal(64, await runner.RunAsync(Parse($"cancel id:{byId.JobId}"), ct));
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(byId, ct))?.Status);
    }

    [Fact(DisplayName = "Signal verb maps to IJobs and applies on a live job")]
    public async Task Signal_applies_on_live_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-signal"), ct);
        var runner = CreateRunner(out _);

        Assert.Equal(0, await runner.RunAsync(Parse($"signal {enqueued.JobRef} approval"), ct));
    }

    [Fact(DisplayName = "Info and status read verbs print the job row")]
    public async Task Info_and_status_print_the_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-info"), ct);
        var runner = CreateRunner(out var output);

        // Addressed by the public ref, the identity the CLI also prints back.
        Assert.Equal(0, await runner.RunAsync(Parse($"info {enqueued.JobRef}"), ct));
        Assert.Equal(0, await runner.RunAsync(Parse($"status {enqueued.JobRef}"), ct));
        var text = output.ToString();
        Assert.Contains($"job: {enqueued.JobRef}", text);
        Assert.Contains("name: add-numbers", text);
        Assert.Contains("status: ready", text);
    }

    [Fact(DisplayName = "A verb resolves a job by idempotency key with an explicit namespace")]
    public async Task IdempotencyKey_lookup_resolves_with_explicit_ns()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("cli-key");
        var enqueued = await EnqueueJobAsync(key, ct);
        var runner = CreateRunner(out _);

        Assert.Equal(0, await runner.RunAsync(Parse($"pause {key} --ns {TestNamespace}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Debug claims only the targeted id, runs it in-process to Succeeded, and input and result surface its payloads")]
    public async Task Debug_runs_the_targeted_job_to_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-debug"), ct);
        var runner = CreateRunner(out var output);

        var exit = await runner.RunAsync(Parse($"debug {enqueued.JobRef}"), ct);

        Assert.Equal(0, exit);
        Assert.Equal(JobStatus.Succeeded, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
        Assert.Contains("run: succeeded", output.ToString());

        // The result verb surfaces the handler's payload: AddNumbers(2, 3) produced Sum = 5. A read takes the id.
        var resultRunner = CreateRunner(out var resultOutput);
        Assert.Equal(0, await resultRunner.RunAsync(Parse($"result id:{enqueued.JobId}"), ct));
        Assert.Contains("5", resultOutput.ToString());

        var inputRunner = CreateRunner(out var inputOutput);
        Assert.Equal(0, await inputRunner.RunAsync(Parse($"input {enqueued.JobRef}"), ct));
        Assert.Equal("""{"left":2,"right":3}""", inputOutput.ToString().TrimEnd());
    }

    [Fact(DisplayName = "Debug on a finished laned job restarts it in place and runs it when its lane is free")]
    public async Task Debug_restarts_a_finished_laned_job_in_place_and_runs_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var finished = await EnqueueLaneStepAsync("solo", ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(finished.JobId, ct));
        var runner = CreateRunner(out var output);

        var exit = await runner.RunAsync(Parse($"debug {finished.JobRef} --actor ops-alice"), ct);

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("run: succeeded", text);
        Assert.Contains($"job: {finished.JobRef}", text);
        Assert.Equal(JobStatus.Succeeded, (await Jobs.GetStatusAsync(finished, ct))?.Status);
        Assert.Equal("ops-alice", (await ReadSingleEventAsync(finished.JobId, EventCode.JobRestarted, ct)).Actor);
    }

    [Fact(DisplayName = "Debug on a finished laned job restarted behind a live member reports it Blocked and stops")]
    public async Task Debug_stops_when_the_restarted_job_waits_in_its_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var finished = await EnqueueLaneStepAsync("queued", ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(finished.JobId, ct));
        var follower = await EnqueueLaneStepAsync("queued", ct);
        var runner = CreateRunner(out var output);

        var exit = await runner.RunAsync(Parse($"debug {finished.JobRef}"), ct);

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains($"job {finished.JobRef} is blocked behind its lane's head", text);
        Assert.DoesNotContain("run:", text);
        Assert.Equal(JobStatus.Blocked, (await Jobs.GetStatusAsync(finished, ct))?.Status);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(follower, ct))?.Status);
    }

    [Fact(DisplayName = "Debug retries a transient row-lock skip while the job stays Ready and due")]
    public async Task Debug_retries_a_transient_row_lock_skip()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no second session can hold the row.");
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-debug-retry"), ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", enqueued.JobId, ct);
        var firstMiss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new SpyClock(Services.GetRequiredService<IClockOperations>(), async token =>
        {
            firstMiss.TrySetResult();
            await released.Task.WaitAsync(SpecWaits.Gate, token);
        });
        var runner = CreateRunner(out var output, clock);

        var debug = runner.RunAsync(Parse($"debug {enqueued.JobRef}"), ct);
        try
        {
            await firstMiss.Task.WaitAsync(SpecWaits.Gate, ct);
            await blocker.RollbackAsync(ct);
        }
        finally
        {
            released.TrySetResult();
        }

        Assert.Equal(0, await debug);
        Assert.Contains("run: succeeded", output.ToString());
        Assert.Equal(JobStatus.Succeeded, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Debug stops at once without retrying when a Ready job is not yet due")]
    public async Task Debug_stops_at_once_when_ready_job_is_not_due()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-debug-future"), ct, delaySeconds: 600);
        var reads = 0;
        var clock = new SpyClock(Services.GetRequiredService<IClockOperations>(), _ =>
        {
            Interlocked.Increment(ref reads);
            return ValueTask.CompletedTask;
        });
        var runner = CreateRunner(out var output, clock);

        var exit = await runner.RunAsync(Parse($"debug {enqueued.JobRef}"), ct);

        Assert.Equal(1, exit);
        Assert.Contains("was not claimable", output.ToString());
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Debug exits one when the attempt fails, for a retry or for good, and zero when the retry succeeds")]
    public async Task Debug_exits_one_when_the_attempt_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        FlakyRecoverProbe.Reset(TestNamespace);
        var flaky = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover"), ct);
        var failing = CreateRunner(out var failingOutput);

        // The first attempt throws with retries left: the job is re-armed, and the failure it counted is the exit code.
        Assert.Equal(1, await failing.RunAsync(Parse($"debug {flaky.JobRef}"), ct));
        Assert.Contains($"job: {flaky.JobRef}", failingOutput.ToString());
        Assert.Contains("run: retrying", failingOutput.ToString());
        Assert.Equal(1, (await Jobs.GetAsync(JobLookup.ByRef(flaky.JobRef), ct))!.FailureCount);

        // The retry succeeds. The failure the job already carried is not this attempt's.
        var retrying = CreateRunner(out var retryingOutput);
        Assert.Equal(0, await retrying.RunAsync(Parse($"debug {flaky.JobRef}"), ct));
        Assert.Contains("run: succeeded", retryingOutput.ToString());

        // An exception that is never retried fails the job for good and counts no failure.
        var stub = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-throw-not-implemented"), ct);
        var forGood = CreateRunner(out _);
        Assert.Equal(1, await forGood.RunAsync(Parse($"debug {stub.JobRef}"), ct));
        Assert.Equal(JobStatus.Failed, (await Jobs.GetStatusAsync(stub, ct))?.Status);
    }

    [Fact(DisplayName = "Restart and debug name the failed at-most-once step they run again, and a debug that restarts nothing names none")]
    public async Task Restart_and_debug_name_the_failed_step_they_run_again()
    {
        var ct = TestContext.Current.CancellationToken;
        const string Notice = "Failed at-most-once steps will run again: \"always-fails\".";
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-fail-uncounted"), ct);

        // The first debug finds the job Ready, so it restarts nothing; its attempt fails the step.
        var first = CreateRunner(out var firstOutput);
        Assert.Equal(1, await first.RunAsync(Parse($"debug {job.JobRef}"), ct));
        Assert.DoesNotContain(Notice, firstOutput.ToString());

        var second = CreateRunner(out var secondOutput);
        Assert.Equal(1, await second.RunAsync(Parse($"debug {job.JobRef}"), ct));
        Assert.Contains(Notice, secondOutput.ToString());

        var restart = CreateRunner(out var restartOutput);
        Assert.Equal(0, await restart.RunAsync(Parse($"restart {job.JobRef}"), ct));
        Assert.Contains(Notice, restartOutput.ToString());
    }

    [Fact(DisplayName = "Debug refuses a job whose namespace this process runs no worker for, and leaves it Ready")]
    public async Task Debug_refuses_a_namespace_with_no_worker_here()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-debug-no-worker"), ct);
        var output = new StringWriter();
        var runner = new CliCommandRunner(
            Jobs,
            [],
            [TestNamespace],
            output,
            output,
            clock: Services.GetRequiredService<IClockOperations>()
        );

        var exit = await runner.RunAsync(Parse($"debug {enqueued.JobRef}"), ct);

        Assert.Equal(1, exit);
        Assert.Equal($"no worker for namespace '{TestNamespace}' is registered in this process.", output.ToString().TrimEnd());
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }

    [Fact(DisplayName = "Events verb prints the job timeline after a run")]
    public async Task Events_prints_the_job_timeline_after_a_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueJobAsync(Unique("cli-events"), ct);
        var runner = CreateRunner(out _);

        Assert.Equal(0, await runner.RunAsync(Parse($"debug {enqueued.JobRef}"), ct));

        var eventsRunner = CreateRunner(out var eventsOutput);
        Assert.Equal(0, await eventsRunner.RunAsync(Parse($"events {enqueued.JobRef}"), ct));
        var text = eventsOutput.ToString();
        Assert.Contains($"Events for job {enqueued.JobRef}", text);
        Assert.Contains("job.execution-succeeded", text);
    }

    private CliCommandRunner CreateRunner(out StringWriter output, IClockOperations? clock = null)
    {
        output = new StringWriter();
        return new CliCommandRunner(
            Jobs,
            [Runtime],
            [TestNamespace],
            output,
            output,
            clock: clock ?? Services.GetRequiredService<IClockOperations>()
        );
    }

    private sealed class SpyClock(IClockOperations inner, Func<CancellationToken, ValueTask> onRead) : IClockOperations
    {
        public async ValueTask<DateTime> GetUtcNowAsync(CancellationToken ct)
        {
            var now = await inner.GetUtcNowAsync(ct);
            await onRead(ct);
            return now;
        }

        public ValueTask<DateTime> GetUtcNowAsync(DbTransaction transaction, CancellationToken ct) => inner.GetUtcNowAsync(transaction, ct);
    }

    private static CliCommand Parse(string commandLine)
    {
        var ok = CliCommandParser.TryParse(commandLine.Split(' '), out var command, out var error);
        Assert.True(ok, error);
        return command;
    }

    private async Task<EnqueueJobResponse> EnqueueLaneStepAsync(string lane, CancellationToken ct) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, lane)), Lane: lane),
            ct
        );

    private async Task<EnqueueJobResponse> EnqueueJobAsync(string idempotencyKey, CancellationToken ct, int? delaySeconds = null)
    {
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();
        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(new AddNumbers(2, 3));

        return await Jobs.EnqueueAsync(
            new EnqueueJobRequest(
                JobNamespace: TestNamespace,
                JobName: "add-numbers",
                Input: payload,
                IdempotencyKey: idempotencyKey,
                CorrelationKey: null,
                Priority: null,
                DelaySeconds: delaySeconds
            ),
            ct
        );
    }
}
