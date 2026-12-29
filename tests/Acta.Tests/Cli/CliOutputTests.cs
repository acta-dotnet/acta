using System.Reflection;
using System.Text.Json;
using Acta.AspNetCore;
using Xunit;

namespace Acta.Tests.Cli;

public class CliOutputTests
{
    private static readonly WorkerRef ExplainWorkerRef = new(new Guid("019826f0-0000-7000-8000-000000000011"));
    private static readonly JobRef SampleJobRef = new(new Guid("019826f0-0000-7000-8000-000000000042"));

    /// <summary>The lines a writer printed, blank ones kept.</summary>
    private static string[] Lines(StringWriter w) => w.ToString().TrimEnd().Split(Environment.NewLine);

    /// <summary>An expected JSON text written over several lines, joined into the one line the writers print.</summary>
    private static string OneLine(string json) => string.Concat(json.Split('\n').Select(line => line.Trim()));

    [Fact]
    public void Control_plain_writes_key_value_lines()
    {
        var w = new StringWriter();
        CliOutput.WriteControl(
            w,
            "pause",
            SampleJobRef,
            new PauseJobResponse(123, ControlAction.Applied, JobStatus.Paused, 4),
            json: false
        );
        Assert.Equal([$"job: {SampleJobRef}", "action: applied", "status: paused"], Lines(w));
    }

    // One casing for a code on every line a human reads, the wire form the --json output and the API write.
    [Fact]
    public void Plain_lines_spell_each_code_as_the_json_does()
    {
        var plain = new StringWriter();
        var json = new StringWriter();
        var already = new PauseJobResponse(123, ControlAction.AlreadyInState, JobStatus.Paused, 4);
        CliOutput.WriteControl(plain, "pause", SampleJobRef, already, json: false);
        CliOutput.WriteControl(json, "pause", SampleJobRef, already, json: true);
        CliOutput.WriteStatus(plain, SampleJobRef, JobStatus.Succeeded, json: false);
        CliOutput.WriteDebugRun(plain, SampleJobRef, nameof(RunOnceStatus.NothingClaimed), JobStatus.Ready, json: false);

        Assert.Contains("action: already-in-state", plain.ToString());
        Assert.Contains("\"action\":\"already-in-state\"", json.ToString());
        Assert.Contains("status: succeeded", plain.ToString());
        Assert.Contains("run: nothing-claimed", plain.ToString());
        Assert.Contains("status: ready", plain.ToString());
    }

    [Fact]
    public void Control_json_writes_wire_record()
    {
        var w = new StringWriter();
        CliOutput.WriteControl(w, "pause", SampleJobRef, new PauseJobResponse(123, ControlAction.Applied, JobStatus.Paused, 4), json: true);
        Assert.Equal($$"""{"verb":"pause","jobRef":"{{SampleJobRef}}","action":"applied","status":"paused"}""", w.ToString().Trim());
    }

    [Fact]
    public void Snapshot_plain_writes_identity_and_status()
    {
        var w = new StringWriter();
        var s = Snapshot(JobStatus.Ready, tenantId: null);
        CliOutput.WriteSnapshot(w, s, json: false);
        Assert.Equal(
            [
                $"job: {s.JobRef}",
                "namespace: shop",
                "name: send-email",
                "tenant: (none)",
                "idempotency-key: (none)",
                "status: ready",
                "created-utc: 2026-06-11T08:00:00Z",
                "failure-count: 0",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Snapshot_json_names_the_job_and_its_instant_as_every_surface_does()
    {
        var w = new StringWriter();
        var s = Snapshot(JobStatus.Ready, tenantId: null);
        CliOutput.WriteSnapshot(w, s, json: true);
        Assert.Equal(
            OneLine(
                $$"""
                {"jobRef":"{{s.JobRef}}","jobNamespace":"shop","jobName":"send-email","tenantName":null,"idempotencyKey":null,
                "status":"ready","createdAtUtc":"2026-06-11T08:00:00Z","failureCount":0}
                """
            ),
            w.ToString().Trim()
        );
    }

    [Fact]
    public void Snapshot_renders_tenant_when_present_and_none_when_absent()
    {
        var withTenant = Snapshot(JobStatus.Ready, tenantId: 42);
        var plain = new StringWriter();
        CliOutput.WriteSnapshot(plain, withTenant, json: false);
        Assert.Contains("tenant: tenant-42", plain.ToString());

        var json = new StringWriter();
        CliOutput.WriteSnapshot(json, withTenant, json: true);
        Assert.Contains("\"tenantName\":\"tenant-42\"", json.ToString());
        Assert.DoesNotContain("\"tenantId\"", json.ToString());

        var noTenant = Snapshot(JobStatus.Ready, tenantId: null);
        var plainNone = new StringWriter();
        CliOutput.WriteSnapshot(plainNone, noTenant, json: false);
        Assert.Contains("tenant: (none)", plainNone.ToString());

        var jsonNull = new StringWriter();
        CliOutput.WriteSnapshot(jsonNull, noTenant, json: true);
        Assert.Contains("\"tenantName\":null", jsonNull.ToString());
    }

    private static GetJobResponse Snapshot(JobStatus status, int? tenantId, DateTime? createdAtUtc = null) =>
        new(
            JobId: 7,
            JobRef: JobRef.New(),
            Kind: JobKind.Ordinary,
            LineageRootJobId: null,
            LineageRootJobRef: null,
            ParentJobId: null,
            ParentJobRef: null,
            IdempotencyKey: null,
            CorrelationKey: null,
            JobNamespace: "shop",
            JobName: "send-email",
            DefinitionId: 11,
            TenantId: tenantId,
            TenantName: tenantId is null ? null : "tenant-" + tenantId,
            Status: status,
            Priority: JobPriority.Normal,
            Lane: null,
            BlockedBehindJobId: null,
            BlockedBehindJobRef: null,
            ExecutionNumber: 0,
            FailureCount: 0,
            InputFormatId: 0,
            InputByteLength: null,
            ResultFormatId: 0,
            ResultByteLength: null,
            NextRunAtUtc: null,
            LeasedByWorkerId: null,
            LeaseExpiresAtUtc: null,
            ConcurrencyKey: null,
            RetentionUntilUtc: null,
            CreatedAtUtc: createdAtUtc ?? new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
            ModifiedAtUtc: new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
            LeasedByWorkerRef: null,
            Version: 3
        );

    // One spelling for an instant on every surface: each CLI line and --json field writes it as the API does.
    [Theory]
    [InlineData(0)]
    [InlineData(1_720_000)]
    [InlineData(1_720_005)]
    public void Every_instant_the_cli_prints_reads_as_the_api_writes_it(long fractionTicks)
    {
        var instant = new DateTime(2026, 11, 8, 4, 47, 22, DateTimeKind.Utc).AddTicks(fractionTicks);
        var api = JsonSerializer.Serialize(instant, typeof(DateTime), ActaApiJsonContext.Default).Trim('"');
        var page = new ListEventsResponse(
            [Event(EventCode.JobFailed, createdAtUtc: instant)],
            NextCursor: null,
            HasMore: false,
            PageSize: 50,
            TotalCount: null
        );
        var snapshot = Snapshot(JobStatus.Ready, tenantId: null, createdAtUtc: instant);
        var explanation = SentinelExplanation(
            lease: new ExplainJobLease(
                WorkerId: SentinelWorkerId,
                WorkerVersion: null,
                ExpiresAtUtc: instant,
                Expired: true,
                WorkerLastSeenAtUtc: instant,
                WorkerDead: true,
                RecoveryExpectation: "Recovery should return it to Ready on its next pass.",
                WorkerRef: SentinelWorkerRef
            )
        );

        var plain = new StringWriter();
        CliOutput.WriteEvents(plain, SampleJobRef, page, json: false);
        CliOutput.WriteSnapshot(plain, snapshot, json: false);
        CliOutput.WriteExplanation(plain, explanation, json: false);
        var json = new StringWriter();
        CliOutput.WriteEvents(json, SampleJobRef, page, json: true);
        CliOutput.WriteSnapshot(json, snapshot, json: true);
        CliOutput.WriteExplanation(json, explanation, json: true);

        Assert.Contains($"{api}  job.failed", plain.ToString());
        Assert.Contains($"created-utc: {api}{Environment.NewLine}", plain.ToString());
        Assert.Contains($"lease expired at {api}.", plain.ToString());
        Assert.Contains($"- Last heartbeat at {api}.", plain.ToString());
        Assert.Equal(5, json.ToString().Split($"\":\"{api}\"").Length);
    }

    [Fact]
    public void Control_null_status_prints_none_and_json_null()
    {
        var notFound = new CancelJobResponse(0, ControlAction.NotFound, null, null);
        var plain = new StringWriter();
        CliOutput.WriteControl(plain, "cancel", SampleJobRef, notFound, json: false);
        Assert.Equal([$"job: {SampleJobRef}", "action: not-found", "status: (none)"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteControl(json, "cancel", SampleJobRef, notFound, json: true);
        Assert.Equal($$"""{"verb":"cancel","jobRef":"{{SampleJobRef}}","action":"not-found","status":null}""", json.ToString().Trim());
    }

    // Only the signal verbs answer with a reason, so only their output carries one.
    [Fact]
    public void Control_prints_why_a_signal_was_refused()
    {
        var refused = new RaiseJobSignalResponse(123, ControlAction.Rejected, JobStatus.Succeeded, "job-finished");
        var plain = new StringWriter();
        CliOutput.WriteControl(plain, "signal", SampleJobRef, refused, json: false);
        Assert.Equal([$"job: {SampleJobRef}", "action: rejected", "status: succeeded", "reason: job-finished"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteControl(json, "signal", SampleJobRef, refused, json: true);
        Assert.Equal(
            $$"""{"verb":"signal","jobRef":"{{SampleJobRef}}","action":"rejected","status":"succeeded","reason":"job-finished"}""",
            json.ToString().Trim()
        );
    }

    private static ListEventsItem Event(
        EventCode code,
        string? message = null,
        string? details = null,
        string? actor = null,
        DateTime? createdAtUtc = null,
        bool fromAWorker = true
    ) =>
        new(
            EventId: 1,
            EventCode: code,
            CreatedAtUtc: createdAtUtc ?? new DateTime(2026, 6, 21, 12, 30, 1, DateTimeKind.Utc),
            JobNamespace: "shop",
            Entity: EntityKind.Job,
            EntityId: 7,
            Subject: null,
            JobName: "send-invoice",
            JobRef: JobRef.New(),
            LineageRootJobId: null,
            LineageRootJobRef: null,
            DefinitionId: null,
            TenantId: null,
            TenantName: null,
            WorkerId: fromAWorker ? 3 : null,
            WorkerRef: fromAWorker ? WorkerRef.New() : null,
            ExecutionNumber: fromAWorker ? 1 : null,
            DurationMs: null,
            WaitMs: null,
            Message: message,
            Actor: actor,
            DetailsText: details
        );

    [Fact]
    public void Events_plain_writes_one_line_per_event_with_message_actor_and_details()
    {
        var w = new StringWriter();
        var failed = Event(EventCode.JobFailed, "boom in handler", """{"reason":"unhandled-exception"}""");
        var page = new ListEventsResponse(
            [Event(EventCode.JobResumed, actor: "Jože Kovač", fromAWorker: false), failed],
            NextCursor: null,
            HasMore: false,
            PageSize: 50,
            TotalCount: null
        );

        CliOutput.WriteEvents(w, SampleJobRef, page, json: false);

        Assert.Equal(
            [
                $"Events for job {SampleJobRef} (newest first)",
                "",
                "2026-06-21T12:30:01Z  job.resumed",
                "  actor: Jože Kovač",
                $"2026-06-21T12:30:01Z  job.failed  worker {failed.WorkerRef}  exec 1",
                "  message: boom in handler",
                """  details: {"reason":"unhandled-exception"}""",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Events_plain_empty_page_prints_no_events()
    {
        var w = new StringWriter();
        var page = new ListEventsResponse([], NextCursor: null, HasMore: false, PageSize: 50, TotalCount: null);
        CliOutput.WriteEvents(w, SampleJobRef, page, json: false);
        Assert.Equal([$"Events for job {SampleJobRef} (newest first)", "", "(no events)"], Lines(w));
    }

    [Fact]
    public void Events_json_writes_event_array_and_next_cursor()
    {
        var w = new StringWriter();
        var failed = Event(EventCode.JobFailed, "boom", """{"reason":"unhandled-exception"}""");
        var page = new ListEventsResponse(
            [failed, Event(EventCode.JobResumed, actor: "ops-jane", fromAWorker: false)],
            NextCursor: "next-cur",
            HasMore: true,
            PageSize: 50,
            TotalCount: null
        );

        CliOutput.WriteEvents(w, SampleJobRef, page, json: true);

        Assert.Equal(
            OneLine(
                $$"""
                {"jobRef":"{{SampleJobRef}}","events":[
                {"createdAtUtc":"2026-06-21T12:30:01Z","eventCode":"job.failed","message":"boom","actor":null,
                "detailsText":"{\"reason\":\"unhandled-exception\"}","workerRef":"{{failed.WorkerRef}}","executionNumber":1},
                {"createdAtUtc":"2026-06-21T12:30:01Z","eventCode":"job.resumed","message":null,"actor":"ops-jane","detailsText":null}],
                "nextCursor":"next-cur"}
                """
            ),
            w.ToString().Trim()
        );
    }

    [Fact]
    public void Snapshot_failed_hints_at_the_explain_and_events_commands()
    {
        var w = new StringWriter();
        CliOutput.WriteSnapshot(w, SentinelSnapshot(), json: false);
        Assert.Equal(
            [
                $"job: {SampleJobRef}",
                "namespace: shop",
                "name: send-email",
                "tenant: acme-eu",
                "idempotency-key: invoice-7",
                "status: failed",
                "created-utc: 2026-06-11T08:00:00Z",
                "failure-count: 3",
                $"explain: run 'jobs explain {SampleJobRef}' for a plain-English account and next action",
                $"events: run 'jobs events {SampleJobRef}' for the timeline and failure reason",
            ],
            Lines(w)
        );
    }

    private static ExplainJobResponse Explanation(
        JobStatus status = JobStatus.Suspended,
        string? headline = null,
        ExplainJobWait? activeWait = null,
        string? reason = null,
        IReadOnlyList<ExplainJobAction>? nextActions = null
    ) =>
        new(
            JobId: 4821,
            JobRef: SampleJobRef,
            JobNamespace: "payments",
            JobName: "checkout",
            Status: status,
            StatusMeaning: JobStatus.Suspended.Description,
            Headline: headline ?? "Suspended, waiting for signal \"fraud-review\".",
            ActiveWait: activeWait ?? new ExplainJobWait(CheckpointKind.Signal, "fraud-review", null),
            Lease: null,
            LastExecutedBy: $"{ExplainWorkerRef} (version payments-v42)",
            Steps: [new ExplainJobStep("reserve-stock", StepStatus.Succeeded, "succeeded and will not rerun")],
            StepsHasMore: true,
            Reason: reason,
            NextActions: nextActions
                ?? [new ExplainJobAction("raise-signal", "raise signal \"fraud-review\""), new ExplainJobAction("cancel", "cancel the job")]
        );

    [Fact]
    public void Explanation_plain_writes_headline_steps_and_next_action()
    {
        var w = new StringWriter();
        CliOutput.WriteExplanation(w, Explanation(), json: false);

        Assert.Equal(
            [
                $"{SampleJobRef}  payments/checkout",
                "Suspended, waiting for signal \"fraud-review\".",
                "",
                "Last activity:",
                $"- Last executed on worker {ExplainWorkerRef} (version payments-v42).",
                "",
                "Durable work:",
                "- Step \"reserve-stock\" succeeded and will not rerun.",
                "- Older steps are not shown.",
                "",
                "Next actions:",
                "- Raise signal \"fraud-review\".",
                "- Cancel the job.",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Explanation_plain_ends_with_its_last_section_when_there_is_no_next_action()
    {
        var w = new StringWriter();
        CliOutput.WriteExplanation(w, Explanation(nextActions: []), json: false);

        Assert.Equal("- Older steps are not shown.", Lines(w)[^1]);
    }

    [Fact]
    public void Explanation_plain_writes_reason_worker_recovery_and_next_actions()
    {
        var w = new StringWriter();
        var explanation = new ExplainJobResponse(
            JobId: 4821,
            JobRef: JobRef.New(),
            JobNamespace: "payments",
            JobName: "checkout",
            Status: JobStatus.Executing,
            StatusMeaning: JobStatus.Executing.Description,
            Headline: "Executing, but its lease expired 2m ago.",
            ActiveWait: null,
            Lease: new ExplainJobLease(
                WorkerId: 17,
                WorkerVersion: "payments-v42",
                ExpiresAtUtc: new DateTime(2026, 7, 4, 11, 58, 0, DateTimeKind.Utc),
                Expired: true,
                WorkerLastSeenAtUtc: new DateTime(2026, 7, 4, 11, 56, 0, DateTimeKind.Utc),
                WorkerDead: true,
                RecoveryExpectation: "Recovery should return it to Ready on its next pass.",
                WorkerRef: ExplainWorkerRef
            ),
            LastExecutedBy: null,
            Steps: [],
            StepsHasMore: false,
            Reason: "worker shutdown",
            NextActions:
            [
                new ExplainJobAction("wait-recovery", "wait for crash recovery to reclaim the job on its next pass"),
                new ExplainJobAction("cancel", "cancel the job if it should not continue"),
            ]
        );

        CliOutput.WriteExplanation(w, explanation, json: false);

        Assert.Equal(
            [
                $"{explanation.JobRef}  payments/checkout",
                "Executing, but its lease expired 2m ago.",
                "",
                "Reason:",
                "- worker shutdown",
                "",
                "Worker:",
                $"- Worker {ExplainWorkerRef} (version payments-v42), lease expired at 2026-07-04T11:58:00Z.",
                "- Last heartbeat at 2026-07-04T11:56:00Z.",
                "- Worker is marked Dead.",
                "- Recovery should return it to Ready on its next pass.",
                "",
                "Next actions:",
                "- Wait for crash recovery to reclaim the job on its next pass.",
                "- Cancel the job if it should not continue.",
            ],
            Lines(w)
        );
    }

    // A lease can outlive its holder's row; the worker lines then say so and give no heartbeat.
    [Fact]
    public void Explanation_plain_says_a_lease_holder_is_no_longer_registered()
    {
        var w = new StringWriter();
        var lease = new ExplainJobLease(
            WorkerId: SentinelWorkerId,
            WorkerVersion: null,
            ExpiresAtUtc: new DateTime(2026, 7, 4, 11, 58, 0, DateTimeKind.Utc),
            Expired: true,
            WorkerLastSeenAtUtc: null,
            WorkerDead: false,
            RecoveryExpectation: "Recovery should return it to Ready on its next pass.",
            WorkerRef: null
        );

        CliOutput.WriteExplanation(w, SentinelExplanation(lease: lease), json: false);

        Assert.Equal(
            [
                $"{SampleJobRef}  payments/checkout",
                "Executing, but its lease expired 2m ago.",
                "",
                "Reason:",
                "- worker shutdown",
                "",
                "Worker:",
                "- Worker is no longer registered, lease expired at 2026-07-04T11:58:00Z.",
                "- Recovery should return it to Ready on its next pass.",
                "",
                "Durable work:",
                "- Step \"reserve-stock\" succeeded and will not rerun.",
                "",
                "Next action:",
                "- Cancel the job.",
            ],
            Lines(w)
        );
    }

    // The reason is the handler's exception message or a reason code; the CLI prints it as it was written.
    [Fact]
    public void Explanation_plain_prints_the_reason_as_the_handler_wrote_it()
    {
        var w = new StringWriter();
        var failed = Explanation(status: JobStatus.Failed, headline: "Failed.", reason: "carrier acme-post answered 503");

        CliOutput.WriteExplanation(w, failed, json: false);

        Assert.Contains($"Reason:{Environment.NewLine}- carrier acme-post answered 503{Environment.NewLine}", w.ToString());
    }

    [Fact]
    public void Explanation_plain_writes_timer_wait_as_executor_free_durable_work()
    {
        var w = new StringWriter();
        var explanation = new ExplainJobResponse(
            JobId: 4821,
            JobRef: JobRef.New(),
            JobNamespace: "emails",
            JobName: "send-follow-up",
            Status: JobStatus.Suspended,
            StatusMeaning: JobStatus.Suspended.Description,
            Headline: "Suspended on durable sleep \"cool-down\", due in 12m.",
            ActiveWait: new ExplainJobWait(CheckpointKind.Timer, "cool-down", new DateTime(2026, 7, 4, 12, 12, 0, DateTimeKind.Utc)),
            Lease: null,
            LastExecutedBy: null,
            Steps: [],
            StepsHasMore: false,
            Reason: null,
            NextActions: [new ExplainJobAction("none", "no action needed - it resumes when the timer is due")]
        );

        CliOutput.WriteExplanation(w, explanation, json: false);

        Assert.Equal(
            [
                $"{explanation.JobRef}  emails/send-follow-up",
                "Suspended on durable sleep \"cool-down\", due in 12m.",
                "",
                "Durable work:",
                "- The job holds no executor while waiting.",
                "",
                "Next action:",
                "- No action needed - it resumes when the timer is due.",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Explanation_json_writes_structured_fields()
    {
        var w = new StringWriter();
        CliOutput.WriteExplanation(w, Explanation(), json: true);

        Assert.Equal(
            OneLine(
                $$"""
                {"jobRef":"{{SampleJobRef}}","jobNamespace":"payments","jobName":"checkout","status":"suspended",
                "statusMeaning":"{{JobStatus.Suspended.Description}}",
                "headline":"Suspended, waiting for signal \"fraud-review\".",
                "activeWait":{"kind":"signal","name":"fraud-review","dueAtUtc":null},"lease":null,
                "steps":[{"name":"reserve-stock","status":"succeeded","explanation":"succeeded and will not rerun"}],"stepsHasMore":true,
                "lastExecutedBy":"{{ExplainWorkerRef}} (version payments-v42)","reason":null,
                "nextActions":[{"kind":"raise-signal","description":"raise signal \"fraud-review\""},
                {"kind":"cancel","description":"cancel the job"}]}
                """
            ),
            w.ToString().Trim()
        );
    }

    [Fact]
    public void Explanation_json_gives_a_child_wait_its_childs_ref()
    {
        var child = JobRef.New();
        var waiting = Explanation(activeWait: new ExplainJobWait(CheckpointKind.Child, "slow", null, child, "slow"));
        var w = new StringWriter();
        CliOutput.WriteExplanation(w, waiting, json: true);

        Assert.Contains($"\"name\":\"slow\",\"dueAtUtc\":null,\"childJobRef\":\"{child}\"", w.ToString());
    }

    // The lease carries the holder's deployment version alone; a reader composes it with the ref.
    [Fact]
    public void Explanation_json_writes_the_lease_holders_version()
    {
        var w = new StringWriter();
        var lease = new ExplainJobLease(SentinelWorkerId, "1.0.0", null, false, null, false, "The lease is valid.", SentinelWorkerRef);

        CliOutput.WriteExplanation(w, SentinelExplanation(lease: lease), json: true);

        using var parsed = JsonDocument.Parse(w.ToString());
        Assert.Equal(JsonValueKind.Null, parsed.RootElement.GetProperty("activeWait").ValueKind);
        Assert.Equal(
            OneLine(
                $$"""
                {"workerRef":"{{SentinelWorkerRef}}","workerVersion":"1.0.0","expiresAtUtc":null,"expired":false,
                "workerLastSeenAtUtc":null,"workerDead":false,"recoveryExpectation":"The lease is valid."}
                """
            ),
            parsed.RootElement.GetProperty("lease").GetRawText()
        );
    }

    // --json is read by scripts and terminals, never embedded in a page, so it escapes only what JSON itself requires.
    [Fact]
    public void Json_output_writes_apostrophes_and_plus_signs_as_they_are()
    {
        var w = new StringWriter();
        var explanation = Explanation(
            reason: "carrier's gateway answered 503 for order 7+8",
            nextActions: [new ExplainJobAction("inspect-timeline", "inspect the timeline with 'jobs events'")]
        );

        CliOutput.WriteExplanation(w, explanation, json: true);

        Assert.Contains("\"reason\":\"carrier's gateway answered 503 for order 7+8\"", w.ToString());
        Assert.Contains("\"description\":\"inspect the timeline with 'jobs events'\"", w.ToString());
        using var parsed = JsonDocument.Parse(w.ToString());
        Assert.Equal(
            "inspect the timeline with 'jobs events'",
            parsed.RootElement.GetProperty("nextActions")[0].GetProperty("description").GetString()
        );
    }

    [Fact]
    public void Usage_lists_verbs_and_namespaces()
    {
        var w = new StringWriter();
        CliOutput.WriteUsage(w, ["shop", "billing"]);
        Assert.Equal(
            [
                "Usage: <app> jobs <verb> <job> [options]",
                "       <app> jobs schedule <list|get|upsert|remove|trigger|preview> [args] [options]",
                "       <app> jobs sequence <list|get|ensure> [args] [options]",
                "       <app> jobs enqueue <ns>/<job> [--input <json>] --key <key> [--tenant <tenant>] [--json]",
                "       <app> jobs migrate [--force] [--json]",
                "       <app> jobs deploy [--dry-run] [--force] [--json]",
                "",
                "Verbs:",
                "  info     <job-ref|idempotency-key|id:n>          print the job row",
                "  status   <job-ref|idempotency-key|id:n>          print the current status",
                "  input    <job-ref|idempotency-key|id:n>          print the stored input payload",
                "  result   <job-ref|idempotency-key|id:n>          print the latest result payload",
                "  cancel   <job-ref|idempotency-key>               cancel the job (cascades to children)",
                "  pause    <job-ref|idempotency-key>               pause a job before it runs",
                "  resume   <job-ref|idempotency-key>               resume a paused job at its next run time, or now if past or suspended",
                "  restart  <job-ref|idempotency-key>               reset a non-executing job to ready; a permanent job stays idle until its next firing (see schedule trigger)",
                "  signal   <job-ref|idempotency-key> <name>        raise a signal (add --value for a payload)",
                "  clear-signal <job-ref|idempotency-key> <name>    clear a finished job's signal before a restart",
                "  debug    <job-ref|idempotency-key>               run only this one job in-process (this worker runs nothing else)",
                "  events   <job-ref|idempotency-key|id:n>          print the job's audit timeline newest first",
                "  explain  <job-ref|idempotency-key|id:n>          explain the job's state in plain English + next action",
                "  enqueue  <ns>/<job> --key <key>                  enqueue a job, once its input reads as the job's input type",
                "  schedule list [--ns] [--job] [--origin] [--tenant] [--all] list recurring schedules",
                "  schedule get <ns>/<job>/<name>                   print one schedule's details, origin, tenant, and input",
                "  schedule upsert <ns>/<job>/<name> --expression|--calendar  create or update a runtime dynamic schedule",
                "  schedule remove <ns>/<job>/<name> [--reason]     hard-delete a runtime dynamic schedule",
                "  schedule trigger <ns>/<job>/<name> [--reason]    fire the schedule once now and print the ref of its job",
                "  schedule preview <ns>/<job>/<name> [--from] [--count]  print the schedule's coming firings, in its zone and in UTC",
                "  sequence list [--prefix]                         list sequences and the number each stands at",
                "  sequence get <name>                              print the number a sequence stands at",
                "  sequence ensure <name> --at-least <n>            bring a sequence to at least a number; never lowers it",
                "  migrate                                          apply the Acta migrations this database lacks, then deploy",
                "  deploy                                           write this build's job definitions and schedules, then exit",
                "",
                "Options:",
                "  --reason <msg>   reason message for cancel/pause/resume/restart and schedule upsert/remove/trigger",
                "  --value <json>   JSON payload for signal (omit for a presence-only signal)",
                "  --input <json>   enqueue: the job's input, stored as given",
                "  --key <key>      enqueue: the idempotency key; a key a job already has answers that job and enqueues nothing",
                "  --tenant <name>  enqueue: the tenant the job is about",
                "  --actor <name>   actor a control records on its event (default: the operating system's user name)",
                "  --take <n>       events, schedule list, sequence list: page size (default 50, max 100)",
                "  --after <cursor> events, schedule list, sequence list: continuation cursor from a previous page",
                "  --from <instant> schedule preview: print the firings after this ISO-8601 instant (default: now)",
                "  --count <n>      schedule preview: how many firings to print (default 10, max 50)",
                "  --prefix <text>  sequence list: only the sequences whose names start with this",
                "  --at-least <n>   sequence ensure: the number to bring the sequence to, 0 or more",
                "  --ns <ns>        read the target as an idempotency key in this namespace alone",
                "  --break          debug: raise the debugger and stop at the job's handler entry",
                "  --dry-run        deploy: run the deploy and roll it back, writing nothing; exits as the deploy would",
                "  --force          deploy/migrate: deploy a build that deployed earlier and is no longer current, or contract drift that ContractDriftMode Fail refuses",
                "  --json           print the result as JSON",
                "",
                "A job_... target is a job ref or its address, id:<n> the internal job id (reads only),",
                "and any other target, a bare integer included, an idempotency key in any registered namespace.",
                "A <ns>/<job> target names that job's permanent job too; a target that names several jobs is refused.",
                "",
                "Registered namespaces: shop, billing",
                "Exit codes: 0 applied/found, 1 rejected/failed, 2 not found, 64 usage error, 130 cancelled (Ctrl-C).",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Usage_with_no_namespaces_prints_none()
    {
        var w = new StringWriter();
        CliOutput.WriteUsage(w, []);
        Assert.Contains("Registered namespaces: (none)", w.ToString());
    }

    [Fact]
    public void Migrate_plain_names_each_applied_migration_or_says_the_schema_is_up_to_date()
    {
        var applied = new StringWriter();
        CliOutput.WriteMigrate(applied, "acta", ["M20260101000000_init", "M20260102000000_add_flags"], null, [], json: false);
        Assert.Equal(
            ["applied M20260101000000_init to schema acta", "applied M20260102000000_add_flags to schema acta"],
            applied.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );

        var current = new StringWriter();
        CliOutput.WriteMigrate(current, "acta", [], null, [], json: false);
        Assert.Equal("schema acta is up to date", current.ToString().Trim());
    }

    [Fact]
    public void Migrate_plain_prints_the_ledger_then_the_schema_then_the_deploy()
    {
        var w = new StringWriter();
        CliOutput.WriteMigrate(w, "acta", [], NamedLedger, [DeployedNamespace], json: false);
        Assert.Equal(
            [
                "ledger eu",
                "schema acta is up to date",
                "namespace billing: 1.6.1+b81d04e (Production)",
                "  added    send-receipt",
                "  changed  send-invoice",
                "  12 jobs unchanged",
                "  not declared by this build: old-report",
            ],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );
    }

    [Fact]
    public void Migrate_json_writes_the_ledger_the_schema_the_applied_names_and_the_namespaces()
    {
        var w = new StringWriter();
        CliOutput.WriteMigrate(w, "acta", ["M20260101000000_init"], NamedLedger, [], json: true);
        Assert.Equal(
            "{" + NamedLedgerJson + ",\"schema\":\"acta\",\"applied\":[\"M20260101000000_init\"],\"refused\":false,\"namespaces\":[]}",
            w.ToString().Trim()
        );
    }

    // A migrate whose deploy threw reports the schema it applied, with no ledger.
    [Fact]
    public void Migrate_json_writes_a_null_ledger_when_there_is_none()
    {
        var w = new StringWriter();
        CliOutput.WriteMigrate(w, "acta", ["M20260101000000_init"], null, [], json: true);
        Assert.Equal(
            "{\"ledger\":null,\"schema\":\"acta\",\"applied\":[\"M20260101000000_init\"],\"refused\":false,\"namespaces\":[]}",
            w.ToString().Trim()
        );
    }

    // Fixed, as the sentinel refs below are: a ledger a deploy named eu, with display text.
    private static readonly GetLedgerResponse NamedLedger = new("eu", "EU ledger", "Settlement for the EU entities.");

    private static readonly GetLedgerResponse UnnamedLedger = NamedLedger with
    {
        LedgerName = null,
        DisplayName = null,
        Description = null,
    };

    private const string NamedLedgerJson =
        "\"ledger\":{\"ledgerName\":\"eu\"," + "\"displayName\":\"EU ledger\",\"description\":\"Settlement for the EU entities.\"}";

    [Fact]
    public void Deploy_plain_names_the_ledger_first()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, NamedLedger, [DeployedNamespace], dryRun: false, json: false);
        Assert.Equal(
            ["ledger eu", "namespace billing: 1.6.1+b81d04e (Production)"],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[..2]
        );
    }

    [Fact]
    public void Deploy_plain_says_an_unnamed_ledger_has_no_name()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, UnnamedLedger, [DeployedNamespace], dryRun: false, json: false);
        Assert.Equal("ledger (no name)", w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0]);
    }

    // A dry run of a database's first deploy rolls the new ledger row back, so it has no ledger to name.
    [Fact]
    public void Deploy_plain_writes_no_ledger_line_when_there_is_no_ledger()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [DeployedNamespace], dryRun: true, json: false);
        Assert.Equal(
            "namespace billing: 1.6.1+b81d04e (Production)",
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0]
        );
    }

    [Fact]
    public void Deploy_json_writes_an_unnamed_ledger_with_its_nulls()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, UnnamedLedger, [], dryRun: false, json: true);
        Assert.Equal(
            "{\"ledger\":{\"ledgerName\":null,"
                + "\"displayName\":null,\"description\":null},"
                + "\"dryRun\":false,\"refused\":false,\"namespaces\":[]}",
            w.ToString().Trim()
        );
    }

    private static readonly NamespaceDeployment DeployedNamespace = new(
        "billing",
        "1.6.1+b81d04e",
        "Production",
        "1.6.1+b81d04e",
        IsOlder: false,
        Added: ["send-receipt"],
        Changed: ["send-invoice"],
        Unchanged: 12,
        Undeclared: ["old-report"],
        PayloadDrifts: [],
        NameDrifts: [],
        Refused: false,
        Paused: []
    );

    private static readonly NamespaceDeployment OlderNamespace = new(
        "billing",
        "1.6.0+77c0a12",
        "Production",
        "1.6.1+b81d04e",
        IsOlder: true,
        Added: [],
        Changed: [],
        Unchanged: 0,
        Undeclared: [],
        PayloadDrifts: [],
        NameDrifts: [],
        Refused: false,
        Paused: []
    );

    // send-invoice renames a step, and the build could not read every variable name of it.
    private static readonly NamespaceDeployment RenamedNamespace = DeployedNamespace with
    {
        Added = [],
        Undeclared = [],
        NameDrifts =
        [
            new(
                "send-invoice",
                [
                    new(DurableNameChange.Removed, "step", "charge-card", "at-most-once", null),
                    new(DurableNameChange.Added, "step", "charge", null, "at-most-once"),
                    new(DurableNameChange.Guard, "step", "notify", "none", "check"),
                    new(DurableNameChange.Guard, "step", "refund", "at-most-once", "none"),
                ],
                ["variable"],
                true
            ),
        ],
    };

    [Fact]
    public void Deploy_plain_lists_a_changed_jobs_names_under_it_and_the_kinds_it_could_not_check()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [RenamedNamespace], dryRun: false, json: false);
        Assert.Equal(
            [
                "namespace billing: 1.6.1+b81d04e (Production)",
                "  changed  send-invoice",
                "    removed  step charge-card",
                "    added    step charge",
                "    guard    step notify: none -> check",
                "    weakened step refund: at-most-once -> none",
                "    unknown  variable: not every name was read, so compatibility is not established",
                "  12 jobs unchanged",
            ],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );
    }

    [Fact]
    public void Deploy_plain_lists_a_changed_payload_contract_under_its_job()
    {
        var w = new StringWriter();
        var retyped = new ContractDrift(
            "send-invoice",
            new DefinitionContract("Billing.Invoice", null, 1, "json", 0, "none"),
            new DefinitionContract("Billing.InvoiceV2", null, 1, "json", 0, "none")
        );
        CliOutput.WriteDeploy(
            w,
            null,
            [DeployedNamespace with { Added = [], Undeclared = [], PayloadDrifts = [retyped] }],
            dryRun: false,
            json: false
        );
        Assert.Equal(
            ["  changed  send-invoice", "    payload  input type Billing.Invoice -> Billing.InvoiceV2"],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[1..3]
        );
    }

    [Fact]
    public void Deploy_json_writes_a_changed_payload_contract_as_the_reason_of_a_refusal()
    {
        var w = new StringWriter();
        var retyped = new ContractDrift(
            "send-invoice",
            new DefinitionContract("Billing.Invoice", null, 1, "json", 0, "none"),
            new DefinitionContract("Billing.InvoiceV2", null, 1, "json", 0, "none")
        );
        CliOutput.WriteDeploy(w, null, [DeployedNamespace with { PayloadDrifts = [retyped], Refused = true }], dryRun: false, json: true);
        Assert.Contains(
            "\"refused\":true,\"payloadChanges\":[{\"job\":\"send-invoice\",\"change\":\"input type Billing.Invoice -> Billing.InvoiceV2\"}],",
            w.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Migrate_plain_says_a_refused_deploy_left_the_schema_applied()
    {
        var w = new StringWriter();
        CliOutput.WriteMigrate(w, "acta", ["M20260101000000_init"], null, [RenamedNamespace with { Refused = true }], json: false);
        Assert.Equal(
            ["the deploy was refused, so no definition was written; the schema stays applied", "use --force to deploy it"],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^2..]
        );
    }

    [Fact]
    public void Deploy_plain_says_a_refused_deploy_wrote_nothing_and_names_the_flag()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [RenamedNamespace with { Refused = true }], dryRun: false, json: false);
        Assert.Equal(
            [
                "  refused: contract drift under ContractDriftMode Fail",
                "the deploy was refused, so nothing was written",
                "use --force to deploy it",
            ],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^3..]
        );
    }

    [Fact]
    public void Deploy_plain_says_a_dry_run_wrote_nothing_and_whether_the_deploy_would_be_refused()
    {
        var passes = new StringWriter();
        CliOutput.WriteDeploy(passes, null, [RenamedNamespace], dryRun: true, json: false);
        Assert.Equal(
            "dry run: nothing was written",
            passes.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^1]
        );

        var refused = new StringWriter();
        CliOutput.WriteDeploy(refused, null, [RenamedNamespace with { Refused = true }], dryRun: true, json: false);
        Assert.Equal(
            ["dry run: nothing was written; the deploy would be refused", "use --force to deploy it"],
            refused.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^2..]
        );
    }

    [Fact]
    public void Deploy_json_writes_the_name_changes_the_unknown_kinds_and_the_refusal()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [RenamedNamespace with { Refused = true }], dryRun: true, json: true);
        Assert.Equal(
            "{\"ledger\":null,\"dryRun\":true,\"refused\":true,\"namespaces\":["
                + "{\"namespace\":\"billing\",\"deploymentVersion\":\"1.6.1+b81d04e\",\"environment\":\"Production\","
                + "\"currentDeploymentVersion\":\"1.6.1+b81d04e\",\"older\":false,\"added\":[],\"changed\":[\"send-invoice\"],"
                + "\"unchanged\":12,\"undeclared\":[],\"refused\":true,\"payloadChanges\":[],\"nameChanges\":["
                + "{\"job\":\"send-invoice\",\"kind\":\"step\",\"name\":\"charge-card\",\"change\":\"removed\"},"
                + "{\"job\":\"send-invoice\",\"kind\":\"step\",\"name\":\"charge\",\"change\":\"added\"},"
                + "{\"job\":\"send-invoice\",\"kind\":\"step\",\"name\":\"notify\",\"change\":\"guard\",\"storedGuard\":\"none\",\"buildGuard\":\"check\"},"
                + "{\"job\":\"send-invoice\",\"kind\":\"step\",\"name\":\"refund\",\"change\":\"guard\",\"storedGuard\":\"at-most-once\",\"buildGuard\":\"none\"}],"
                + "\"unknown\":[{\"job\":\"send-invoice\",\"kinds\":[\"variable\"]}]}]}",
            w.ToString().Trim()
        );
    }

    [Fact]
    public void Deploy_plain_says_an_older_build_changed_nothing_and_names_the_flag()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [OlderNamespace], dryRun: false, json: false);
        Assert.Equal(
            [
                "namespace billing: deployed at 1.6.1+b81d04e",
                "  this build (1.6.0+77c0a12) deployed earlier; nothing changed",
                "  use --force to deploy it",
            ],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );
    }

    [Fact]
    public void Deploy_plain_leaves_out_an_unknown_environment_and_an_empty_undeclared_list()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(
            w,
            null,
            [DeployedNamespace with { EnvironmentName = null, Added = [], Changed = [], Undeclared = [] }],
            dryRun: false,
            json: false
        );
        Assert.Equal(
            ["namespace billing: 1.6.1+b81d04e", "  12 jobs unchanged"],
            w.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        );
    }

    [Theory]
    [InlineData(0, "  0 jobs unchanged")]
    [InlineData(1, "  1 job unchanged")]
    [InlineData(2, "  2 jobs unchanged")]
    public void Deploy_plain_names_what_it_counts_as_unchanged(int unchanged, string line)
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [DeployedNamespace with { Unchanged = unchanged }], dryRun: false, json: false);
        Assert.Contains(line, w.ToString().Split(Environment.NewLine));
    }

    [Fact]
    public void Deploy_plain_says_so_when_the_host_runs_no_worker()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, null, [], dryRun: false, json: false);
        Assert.Equal("no worker namespace is registered in this host; no namespace to deploy", w.ToString().Trim());
    }

    [Fact]
    public void Deploy_json_writes_the_ledger_and_each_namespace_with_what_changed()
    {
        var w = new StringWriter();
        CliOutput.WriteDeploy(w, NamedLedger, [DeployedNamespace, OlderNamespace], dryRun: false, json: true);
        Assert.Equal(
            "{"
                + NamedLedgerJson
                + ",\"dryRun\":false,\"refused\":false,\"namespaces\":["
                + "{\"namespace\":\"billing\",\"deploymentVersion\":\"1.6.1+b81d04e\",\"environment\":\"Production\","
                + "\"currentDeploymentVersion\":\"1.6.1+b81d04e\",\"older\":false,\"added\":[\"send-receipt\"],"
                + "\"changed\":[\"send-invoice\"],\"unchanged\":12,\"undeclared\":[\"old-report\"],\"refused\":false,"
                + "\"payloadChanges\":[],\"nameChanges\":[],\"unknown\":[]},"
                + "{\"namespace\":\"billing\",\"deploymentVersion\":\"1.6.0+77c0a12\",\"environment\":\"Production\","
                + "\"currentDeploymentVersion\":\"1.6.1+b81d04e\",\"older\":true,\"added\":[],\"changed\":[],\"unchanged\":0,"
                + "\"undeclared\":[],\"refused\":false,\"payloadChanges\":[],\"nameChanges\":[],\"unknown\":[]}]}",
            w.ToString().Trim()
        );
    }

    [Fact]
    public void DebugRun_prints_outcome_and_handles_null_status()
    {
        var plain = new StringWriter();
        CliOutput.WriteDebugRun(plain, SampleJobRef, nameof(RunOnceStatus.Succeeded), JobStatus.Succeeded, json: false);
        Assert.Equal([$"job: {SampleJobRef}", "run: succeeded", "status: succeeded"], Lines(plain));

        var gone = new StringWriter();
        CliOutput.WriteDebugRun(gone, SampleJobRef, nameof(RunOnceStatus.Retrying), null, json: false);
        Assert.Equal([$"job: {SampleJobRef}", "run: retrying", "status: (none)"], Lines(gone));

        var json = new StringWriter();
        CliOutput.WriteDebugRun(json, SampleJobRef, nameof(RunOnceStatus.Retrying), null, json: true);
        Assert.Equal($$"""{"jobRef":"{{SampleJobRef}}","run":"retrying","status":null}""", json.ToString().Trim());
    }

    [Fact]
    public void DebugRun_says_when_the_firing_was_manual()
    {
        var plain = new StringWriter();
        CliOutput.WriteDebugRun(plain, SampleJobRef, nameof(RunOnceStatus.Succeeded), JobStatus.Idle, json: false, manualFiring: true);
        Assert.Equal(
            [$"job: {SampleJobRef}", "run: succeeded", "status: idle", "firing: manual, so ctx.TriggeringSchedules was empty"],
            Lines(plain)
        );

        var json = new StringWriter();
        CliOutput.WriteDebugRun(json, SampleJobRef, nameof(RunOnceStatus.Succeeded), JobStatus.Idle, json: true, manualFiring: true);
        Assert.Equal($$"""{"jobRef":"{{SampleJobRef}}","run":"succeeded","status":"idle","firing":"manual"}""", json.ToString().Trim());
    }

    [Theory]
    [InlineData(EnqueueJobAction.Inserted, "inserted")]
    [InlineData(EnqueueJobAction.Deduplicated, "deduplicated")]
    public void Enqueue_writes_the_ref_and_what_the_enqueue_did(EnqueueJobAction action, string code)
    {
        var enqueued = new EnqueueJobResponse(SentinelJobId, SampleJobRef, action);

        var plain = new StringWriter();
        CliOutput.WriteEnqueue(plain, enqueued, json: false);
        Assert.Equal([$"job: {SampleJobRef}", $"action: {code}"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteEnqueue(json, enqueued, json: true);
        Assert.Equal($$"""{"jobRef":"{{SampleJobRef}}","action":"{{code}}"}""", json.ToString().Trim());
    }

    [Fact]
    public void Status_writes_the_ref_and_the_status()
    {
        var plain = new StringWriter();
        CliOutput.WriteStatus(plain, SampleJobRef, JobStatus.Executing, json: false);
        Assert.Equal([$"job: {SampleJobRef}", "status: executing"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteStatus(json, SampleJobRef, JobStatus.Executing, json: true);
        Assert.Equal($$"""{"jobRef":"{{SampleJobRef}}","status":"executing"}""", json.ToString().Trim());
    }

    // Every internal id a CLI fixture can carry is a distinctive sentinel, so a writer that prints
    // one is caught by the digits themselves - not by a field name a rename could slip past. The
    // counterpart assertion is that the ref or key the operator addresses the row by IS printed, so
    // the gate cannot be satisfied by writing nothing. Each writer runs plain and --json.

    private const long SentinelJobId = 424242;
    private const long SentinelLineageRootJobId = 424243;
    private const long SentinelParentJobId = 424244;
    private const int SentinelDefinitionId = 424245;
    private const int SentinelTenantId = 424246;
    private const int SentinelWorkerId = 424247;
    private const long SentinelJobEventId = 424248;
    private const int SentinelLeasedByWorkerId = 424249;

    private static readonly string[] InternalIdSentinels = ["424242", "424243", "424244", "424245", "424246", "424247", "424248", "424249"];

    // Fixed, never JobRef.New(): a contract test that mints a random ref has a nonzero chance of
    // rendering a sentinel digit run and failing for a reason that has nothing to do with the contract.
    private static readonly WorkerRef SentinelWorkerRef = new(new Guid("019826f0-0000-7000-8000-0000000000aa"));
    private static readonly JobRef SentinelLineageRootJobRef = new(new Guid("019826f0-0000-7000-8000-0000000000ab"));
    private static readonly JobRef SentinelParentJobRef = new(new Guid("019826f0-0000-7000-8000-0000000000ac"));
    private const string SentinelTenantName = "acme-eu";
    private const string SentinelCursor = "cursor-token";

    // The writer surface is walked rather than trusted: a Write* method added tomorrow lands in none of
    // the theories below and would ship unprotected. Same philosophy as the openapi gate - enumerate the
    // real surface and compare it to a literal, so the gate fails on the day the surface grows.
    private static readonly string[] CoveredWriters =
    [
        nameof(CliOutput.WriteControl),
        nameof(CliOutput.WriteDebugRun),
        nameof(CliOutput.WriteEnqueue),
        nameof(CliOutput.WriteEvents),
        nameof(CliOutput.WriteExplanation),
        nameof(CliOutput.WriteScheduleDetail),
        nameof(CliOutput.WriteScheduleList),
        nameof(CliOutput.WriteSchedulePreview),
        nameof(CliOutput.WriteScheduleRemove),
        nameof(CliOutput.WriteScheduleTrigger),
        nameof(CliOutput.WriteScheduleUpsert),
        nameof(CliOutput.WriteSequence),
        nameof(CliOutput.WriteSequenceList),
        nameof(CliOutput.WriteSnapshot),
        nameof(CliOutput.WriteStatus),
        // Usage text lists verbs and namespace names, migrate prints a schema and migration names, and
        // deploy prints namespace names, job names and versions; both print the ledger, whose response
        // carries its ref and no integer id. A sequence is its name and its number. So none has an integer
        // identity to leak. Listed here so the surface comparison stays exact rather than filtered.
        nameof(CliOutput.WriteDeploy),
        nameof(CliOutput.WriteMigrate),
        nameof(CliOutput.WriteUsage),
    ];

    [Fact]
    public void Every_cli_writer_is_covered_by_the_no_integer_identity_theories()
    {
        var actual = typeof(CliOutput)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name.StartsWith("Write", StringComparison.Ordinal))
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);

        // Set equality both ways: a new writer fails as an uncovered addition, and a deleted one fails
        // as a stale entry, so the literal cannot rot in either direction.
        Assert.Equal(CoveredWriters.OrderBy(n => n, StringComparer.Ordinal), actual);
    }

    private static void AssertRefsOnly(string text, params string[] expected)
    {
        foreach (var sentinel in InternalIdSentinels)
        {
            Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal);
        }
        foreach (var value in expected)
        {
            Assert.Contains(value, text, StringComparison.Ordinal);
        }
    }

    private static readonly DateTime ScheduleInstant = new(2026, 6, 12, 9, 0, 0, DateTimeKind.Utc);
    private static readonly ScheduleLookup SentinelSchedule = new("billing", "send-digest", "acme-daily");

    /// <summary>
    /// One schedule row in its two shapes: a tenant's, with an input and a next occurrence, or a bounded one, which has
    /// none of the three and fires a permanent job.
    /// </summary>
    private static ListSchedulesItem SentinelScheduleItem(bool bounded = false) =>
        new(
            ScheduleId: SentinelWorkerId,
            JobId: SentinelJobId,
            DefinitionId: SentinelDefinitionId,
            JobNamespace: "billing",
            JobName: "send-digest",
            ScheduleName: bounded ? "june-window" : "acme-daily",
            ExpressionKind: ScheduleExpressionKind.Cron,
            Expression: "0 9 * * *",
            TimeZoneId: "UTC",
            MisfireStrategy: MisfireStrategy.Skip,
            NextOccurrenceAtUtc: bounded ? null : ScheduleInstant,
            NextEvaluationAtUtc: ScheduleInstant,
            EvaluationStatus: ScheduleEvaluationStatus.Scheduled,
            Status: ScheduleStatus.Active,
            PausedUntilUtc: null,
            CreatedAtUtc: ScheduleInstant,
            ModifiedAtUtc: ScheduleInstant,
            Version: 2,
            JobRef: bounded ? SampleJobRef : null,
            MaxOutstanding: 1,
            OutstandingCount: 0,
            FullBehavior: ScheduleFullBehavior.Wait,
            ScheduledDelivery: bounded ? ScheduledDelivery.Permanent : ScheduledDelivery.PerOccurrence,
            ExpireAfterSeconds: null,
            ExpireAction: null,
            AvailabilityCalendarName: null,
            StartAtUtc: null,
            EndBeforeUtc: null,
            Origin: ScheduleOrigin.Dynamic,
            TenantName: bounded ? null : SentinelTenantName,
            HasInput: !bounded
        );

    /// <summary>
    /// The same two shapes in full: the bounded one also names an availability calendar and a window that has closed.
    /// </summary>
    private static GetScheduleResponse SentinelScheduleDetail(bool bounded = false) =>
        new(
            ScheduleId: SentinelWorkerId,
            JobId: SentinelJobId,
            DefinitionId: SentinelDefinitionId,
            JobNamespace: "billing",
            JobName: "send-digest",
            ScheduleName: bounded ? "june-window" : "acme-daily",
            ExpressionKind: ScheduleExpressionKind.Cron,
            Expression: "0 9 * * *",
            TimeZoneId: "UTC",
            MisfireStrategy: MisfireStrategy.Skip,
            NextOccurrenceAtUtc: bounded ? null : ScheduleInstant,
            NextEvaluationAtUtc: ScheduleInstant,
            EvaluationStatus: ScheduleEvaluationStatus.Scheduled,
            Status: ScheduleStatus.Active,
            PausedUntilUtc: null,
            CreatedAtUtc: ScheduleInstant,
            ModifiedAtUtc: ScheduleInstant,
            Version: 2,
            JobRef: bounded ? SampleJobRef : null,
            MaxOutstanding: 1,
            OutstandingCount: 0,
            FullBehavior: ScheduleFullBehavior.Wait,
            ScheduledDelivery: bounded ? ScheduledDelivery.Permanent : ScheduledDelivery.PerOccurrence,
            ExpireAfterSeconds: null,
            ExpireAction: null,
            AvailabilityCalendarName: bounded ? "office-hours" : null,
            StartAtUtc: bounded ? new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            EndBeforeUtc: bounded ? new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc) : null,
            Origin: ScheduleOrigin.Dynamic,
            TenantName: bounded ? null : SentinelTenantName,
            InputFormat: bounded ? null : "json",
            InputText: bounded ? null : "{\"tag\":\"vip\"}"
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Schedule_writers_never_leak_internal_ids(bool json)
    {
        var listWriter = new StringWriter();
        CliOutput.WriteScheduleList(
            listWriter,
            new ListSchedulesResponse([SentinelScheduleItem(), SentinelScheduleItem(bounded: true)], null, false, 50, null),
            json
        );
        AssertRefsOnly(listWriter.ToString(), "acme-daily", SentinelTenantName, SampleJobRef.ToString());

        var detailWriter = new StringWriter();
        CliOutput.WriteScheduleDetail(detailWriter, SentinelScheduleDetail(), json);
        CliOutput.WriteScheduleDetail(detailWriter, SentinelScheduleDetail(bounded: true), json);
        AssertRefsOnly(detailWriter.ToString(), "acme-daily", SentinelTenantName, SampleJobRef.ToString());

        var upsertWriter = new StringWriter();
        CliOutput.WriteScheduleUpsert(
            upsertWriter,
            SentinelSchedule,
            new UpsertScheduleResponse(ControlAction.Applied, true, ScheduleStatus.Active, null, ScheduleInstant, 1),
            json
        );
        AssertRefsOnly(upsertWriter.ToString(), "billing/send-digest/acme-daily");

        var removeWriter = new StringWriter();
        CliOutput.WriteScheduleRemove(removeWriter, SentinelSchedule, new RemoveScheduleResponse(ControlAction.Applied, 1), json);
        AssertRefsOnly(removeWriter.ToString(), "billing/send-digest/acme-daily");

        var triggerWriter = new StringWriter();
        CliOutput.WriteScheduleTrigger(
            triggerWriter,
            SentinelSchedule,
            new TriggerScheduleResponse(ControlAction.Applied, ScheduleStatus.Active, null, ScheduleInstant, 2, SampleJobRef),
            json
        );
        AssertRefsOnly(triggerWriter.ToString(), "billing/send-digest/acme-daily", SampleJobRef.ToString());

        var previewWriter = new StringWriter();
        CliOutput.WriteSchedulePreview(
            previewWriter,
            SentinelSchedule,
            new PreviewScheduleResponse("0 9 * * *", "UTC", [ScheduleInstant]),
            fromUtc: null,
            json
        );
        AssertRefsOnly(previewWriter.ToString(), "billing/send-digest/acme-daily");
    }

    [Fact]
    public void Schedule_list_plain_writes_a_line_per_schedule_and_the_next_cursor()
    {
        var w = new StringWriter();
        var page = new ListSchedulesResponse([SentinelScheduleItem(), SentinelScheduleItem(bounded: true)], SentinelCursor, true, 50, null);

        CliOutput.WriteScheduleList(w, page, json: false);

        Assert.Equal(
            [
                "billing/send-digest/acme-daily  [dynamic] active  cron:0 9 * * * (UTC) tenant=acme-eu input=yes  next=2026-06-12T09:00:00Z",
                $"billing/send-digest/june-window  [dynamic] active  cron:0 9 * * * (UTC)  next=(none)  job={SampleJobRef}",
                "next-cursor: cursor-token",
            ],
            Lines(w)
        );
    }

    [Fact]
    public void Schedule_list_json_writes_each_schedule_and_the_paging()
    {
        var w = new StringWriter();
        var page = new ListSchedulesResponse([SentinelScheduleItem(), SentinelScheduleItem(bounded: true)], SentinelCursor, true, 50, null);

        CliOutput.WriteScheduleList(w, page, json: true);

        Assert.Equal(
            OneLine(
                $$"""
                {"items":[
                {"jobNamespace":"billing","jobName":"send-digest","scheduleName":"acme-daily","origin":"dynamic","status":"active",
                "scheduledDelivery":"per-occurrence","expressionKind":"cron","expression":"0 9 * * *","timeZoneId":"UTC",
                "tenantName":"acme-eu","hasInput":true,"nextOccurrenceAtUtc":"2026-06-12T09:00:00Z","version":2,"jobRef":null},
                {"jobNamespace":"billing","jobName":"send-digest","scheduleName":"june-window","origin":"dynamic","status":"active",
                "scheduledDelivery":"permanent","expressionKind":"cron","expression":"0 9 * * *","timeZoneId":"UTC",
                "tenantName":null,"hasInput":false,"nextOccurrenceAtUtc":null,"version":2,"jobRef":"{{SampleJobRef}}"}],
                "hasMore":true,"nextCursor":"cursor-token"}
                """
            ),
            w.ToString().Trim()
        );
    }

    [Fact]
    public void Schedule_list_says_so_when_there_are_no_schedules()
    {
        var empty = new ListSchedulesResponse([], null, false, 50, null);
        var plain = new StringWriter();
        CliOutput.WriteScheduleList(plain, empty, json: false);
        Assert.Equal(["(no schedules)"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteScheduleList(json, empty, json: true);
        Assert.Equal("""{"items":[],"hasMore":false,"nextCursor":null}""", json.ToString().Trim());
    }

    [Fact]
    public void Schedule_detail_plain_writes_a_line_for_what_is_set_and_none_for_the_rest()
    {
        var tenants = new StringWriter();
        CliOutput.WriteScheduleDetail(tenants, SentinelScheduleDetail(), json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/acme-daily",
                "origin: dynamic",
                "status: active",
                "delivery: per-occurrence",
                "expression: cron 0 9 * * * (UTC)",
                "misfire: skip",
                "capacity: 0/1 (wait)",
                "tenant: acme-eu",
                "input-format: json",
                """input: {"tag":"vip"}""",
                "next-utc: 2026-06-12T09:00:00Z",
                "version: 2",
            ],
            Lines(tenants)
        );

        var bounded = new StringWriter();
        CliOutput.WriteScheduleDetail(bounded, SentinelScheduleDetail(bounded: true), json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/june-window",
                "origin: dynamic",
                "status: active",
                "delivery: permanent",
                "expression: cron 0 9 * * * (UTC)",
                "misfire: skip",
                "capacity: 0/1 (wait)",
                "tenant: (none)",
                "input-format: (none)",
                "availability: office-hours",
                "start-utc: 2026-06-01T00:00:00Z",
                "end-utc: 2026-06-10T00:00:00Z",
                "next-utc: (none)",
                "version: 2",
                $"job: {SampleJobRef}",
            ],
            Lines(bounded)
        );
    }

    [Fact]
    public void Schedule_detail_json_writes_every_field_and_null_for_what_is_not_set()
    {
        var tenants = new StringWriter();
        CliOutput.WriteScheduleDetail(tenants, SentinelScheduleDetail(), json: true);
        Assert.Equal(
            OneLine(
                """
                {"jobNamespace":"billing","jobName":"send-digest","scheduleName":"acme-daily","origin":"dynamic","status":"active",
                "scheduledDelivery":"per-occurrence","expressionKind":"cron","expression":"0 9 * * *","timeZoneId":"UTC",
                "misfireStrategy":"skip","maxOutstanding":1,"outstandingCount":0,"fullBehavior":"wait",
                "availabilityCalendarName":null,"tenantName":"acme-eu","inputFormat":"json","inputText":"{\"tag\":\"vip\"}",
                "nextOccurrenceAtUtc":"2026-06-12T09:00:00Z","startAtUtc":null,"endBeforeUtc":null,"version":2,"jobRef":null}
                """
            ),
            tenants.ToString().Trim()
        );

        var bounded = new StringWriter();
        CliOutput.WriteScheduleDetail(bounded, SentinelScheduleDetail(bounded: true), json: true);
        Assert.Equal(
            OneLine(
                $$"""
                {"jobNamespace":"billing","jobName":"send-digest","scheduleName":"june-window","origin":"dynamic","status":"active",
                "scheduledDelivery":"permanent","expressionKind":"cron","expression":"0 9 * * *","timeZoneId":"UTC",
                "misfireStrategy":"skip","maxOutstanding":1,"outstandingCount":0,"fullBehavior":"wait",
                "availabilityCalendarName":"office-hours","tenantName":null,"inputFormat":null,"inputText":null,
                "nextOccurrenceAtUtc":null,"startAtUtc":"2026-06-01T00:00:00Z","endBeforeUtc":"2026-06-10T00:00:00Z","version":2,
                "jobRef":"{{SampleJobRef}}"}
                """
            ),
            bounded.ToString().Trim()
        );
    }

    [Fact]
    public void Schedule_upsert_writes_the_result_and_why_it_was_refused()
    {
        var applied = new UpsertScheduleResponse(ControlAction.Applied, true, ScheduleStatus.Active, null, ScheduleInstant, 1);
        var refused = new UpsertScheduleResponse(
            ControlAction.Rejected,
            false,
            null,
            null,
            null,
            null,
            "Tenant 'acme-eu' is suspended or does not exist."
        );

        var plain = new StringWriter();
        CliOutput.WriteScheduleUpsert(plain, SentinelSchedule, applied, json: false);
        CliOutput.WriteScheduleUpsert(plain, SentinelSchedule, refused, json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/acme-daily",
                "action: applied",
                "created: true",
                "status: active",
                "next-utc: 2026-06-12T09:00:00Z",
                "version: 1",
                "schedule: billing/send-digest/acme-daily",
                "action: rejected",
                "created: false",
                "status: (none)",
                "next-utc: (none)",
                "reason: Tenant 'acme-eu' is suspended or does not exist.",
            ],
            Lines(plain)
        );

        var json = new StringWriter();
        CliOutput.WriteScheduleUpsert(json, SentinelSchedule, applied, json: true);
        CliOutput.WriteScheduleUpsert(json, SentinelSchedule, refused, json: true);
        Assert.Equal(
            [
                """{"schedule":"billing/send-digest/acme-daily","action":"applied","created":true,"status":"active","nextOccurrenceAtUtc":"2026-06-12T09:00:00Z","version":1}""",
                """{"schedule":"billing/send-digest/acme-daily","action":"rejected","created":false,"status":null,"nextOccurrenceAtUtc":null,"version":null,"reason":"Tenant 'acme-eu' is suspended or does not exist."}""",
            ],
            Lines(json)
        );
    }

    [Fact]
    public void Schedule_remove_writes_the_result_and_why_it_was_refused()
    {
        var applied = new RemoveScheduleResponse(ControlAction.Applied, 1);
        var refused = new RemoveScheduleResponse(
            ControlAction.Rejected,
            null,
            "The schedule is declared in code and cannot be removed at runtime."
        );

        var plain = new StringWriter();
        CliOutput.WriteScheduleRemove(plain, SentinelSchedule, applied, json: false);
        CliOutput.WriteScheduleRemove(plain, SentinelSchedule, refused, json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/acme-daily",
                "action: applied",
                "version: 1",
                "schedule: billing/send-digest/acme-daily",
                "action: rejected",
                "reason: The schedule is declared in code and cannot be removed at runtime.",
            ],
            Lines(plain)
        );

        var json = new StringWriter();
        CliOutput.WriteScheduleRemove(json, SentinelSchedule, applied, json: true);
        CliOutput.WriteScheduleRemove(json, SentinelSchedule, refused, json: true);
        Assert.Equal(
            [
                """{"schedule":"billing/send-digest/acme-daily","action":"applied","version":1}""",
                """{"schedule":"billing/send-digest/acme-daily","action":"rejected","version":null,"reason":"The schedule is declared in code and cannot be removed at runtime."}""",
            ],
            Lines(json)
        );
    }

    [Fact]
    public void Schedule_preview_keeps_the_local_time_across_a_clock_change_and_moves_the_utc_one()
    {
        var preview = new PreviewScheduleResponse(
            "0 8 * * *",
            "Europe/Ljubljana",
            [
                new DateTime(2027, 3, 26, 7, 0, 0, DateTimeKind.Utc),
                new DateTime(2027, 3, 27, 7, 0, 0, DateTimeKind.Utc),
                new DateTime(2027, 3, 28, 6, 0, 0, DateTimeKind.Utc),
                new DateTime(2027, 3, 29, 6, 0, 0, DateTimeKind.Utc),
            ]
        );

        var plain = new StringWriter();
        CliOutput.WriteSchedulePreview(plain, SentinelSchedule, preview, fromUtc: null, json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/acme-daily",
                "expression: 0 8 * * * (Europe/Ljubljana)",
                "2027-03-26 08:00:00 +01:00  2027-03-26T07:00:00Z",
                "2027-03-27 08:00:00 +01:00  2027-03-27T07:00:00Z",
                "2027-03-28 08:00:00 +02:00  2027-03-28T06:00:00Z",
                "2027-03-29 08:00:00 +02:00  2027-03-29T06:00:00Z",
            ],
            Lines(plain)
        );

        var json = new StringWriter();
        CliOutput.WriteSchedulePreview(json, SentinelSchedule, preview, fromUtc: null, json: true);
        Assert.Equal(
            """{"schedule":"billing/send-digest/acme-daily","expression":"0 8 * * *","timeZoneId":"Europe/Ljubljana","nextOccurrencesUtc":["2027-03-26T07:00:00Z","2027-03-27T07:00:00Z","2027-03-28T06:00:00Z","2027-03-29T06:00:00Z"]}""",
            json.ToString().Trim()
        );
    }

    /// <summary>An interval counts from an anchor kept to the millisecond, so a firing can stand between two seconds.</summary>
    [Fact]
    public void Schedule_preview_shows_a_fraction_of_a_second_in_both_columns()
    {
        var preview = new PreviewScheduleResponse(
            "00:15:00",
            "Europe/Ljubljana",
            [new DateTime(2027, 3, 26, 7, 0, 0, 750, DateTimeKind.Utc), new DateTime(2027, 3, 26, 7, 15, 0, 750, DateTimeKind.Utc)]
        );

        var plain = new StringWriter();
        CliOutput.WriteSchedulePreview(plain, SentinelSchedule, preview, fromUtc: null, json: false);

        Assert.Equal(
            ["2027-03-26 08:00:00.75 +01:00  2027-03-26T07:00:00.75Z", "2027-03-26 08:15:00.75 +01:00  2027-03-26T07:15:00.75Z"],
            Lines(plain)[2..]
        );
    }

    [Fact]
    public void Schedule_preview_says_when_no_firing_is_left()
    {
        var spent = new PreviewScheduleResponse("0 9 * * *", "UTC", []);
        var from = new DateTimeOffset(2027, 3, 26, 1, 0, 0, TimeSpan.FromHours(1));
        string[] head = ["schedule: billing/send-digest/acme-daily", "expression: 0 9 * * * (UTC)"];

        var fromNow = new StringWriter();
        CliOutput.WriteSchedulePreview(fromNow, SentinelSchedule, spent, fromUtc: null, json: false);
        Assert.Equal([.. head, "(no coming firing)"], Lines(fromNow));

        var fromInstant = new StringWriter();
        CliOutput.WriteSchedulePreview(fromInstant, SentinelSchedule, spent, from, json: false);
        Assert.Equal([.. head, "(no firing after 2027-03-26T00:00:00Z)"], Lines(fromInstant));

        var json = new StringWriter();
        CliOutput.WriteSchedulePreview(json, SentinelSchedule, spent, from, json: true);
        Assert.EndsWith("\"nextOccurrencesUtc\":[]}", json.ToString().Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public void Schedule_trigger_writes_the_job_it_fired_and_none_when_it_was_refused()
    {
        var applied = new TriggerScheduleResponse(ControlAction.Applied, ScheduleStatus.Active, null, ScheduleInstant, 2, SampleJobRef);
        var refused = new TriggerScheduleResponse(ControlAction.Rejected, ScheduleStatus.Paused, null, ScheduleInstant, 2, null);

        var plain = new StringWriter();
        CliOutput.WriteScheduleTrigger(plain, SentinelSchedule, applied, json: false);
        CliOutput.WriteScheduleTrigger(plain, SentinelSchedule, refused, json: false);
        Assert.Equal(
            [
                "schedule: billing/send-digest/acme-daily",
                "action: applied",
                "status: active",
                $"job: {SampleJobRef}",
                "schedule: billing/send-digest/acme-daily",
                "action: rejected",
                "status: paused",
            ],
            Lines(plain)
        );

        var json = new StringWriter();
        CliOutput.WriteScheduleTrigger(json, SentinelSchedule, applied, json: true);
        CliOutput.WriteScheduleTrigger(json, SentinelSchedule, refused, json: true);
        Assert.Equal(
            [
                $$"""{"schedule":"billing/send-digest/acme-daily","action":"applied","status":"active","jobRef":"{{SampleJobRef}}"}""",
                """{"schedule":"billing/send-digest/acme-daily","action":"rejected","status":"paused","jobRef":null}""",
            ],
            Lines(json)
        );
    }

    [Fact]
    public void Sequence_writes_the_name_and_the_number_it_stands_at()
    {
        var plain = new StringWriter();
        CliOutput.WriteSequence(plain, "invoice", 104283, json: false);
        Assert.Equal(["sequence: invoice", "current: 104283"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteSequence(json, "invoice", 104283, json: true);
        Assert.Equal("""{"name":"invoice","current":104283}""", json.ToString().Trim());
    }

    [Fact]
    public void Sequence_list_writes_each_sequence_and_the_next_cursor()
    {
        ListSequencesItem[] items = [new("invoice.2026", 104283), new("invoice.2027", 0)];
        var page = new ListSequencesResponse(items, SentinelCursor, true, 2, null);

        var plain = new StringWriter();
        CliOutput.WriteSequenceList(plain, page, json: false);
        Assert.Equal(["invoice.2026  104283", "invoice.2027  0", "next-cursor: cursor-token"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteSequenceList(json, page, json: true);
        Assert.Equal(
            """{"items":[{"name":"invoice.2026","current":104283},{"name":"invoice.2027","current":0}],"hasMore":true,"nextCursor":"cursor-token"}""",
            json.ToString().Trim()
        );
    }

    [Fact]
    public void Sequence_list_says_so_when_there_are_no_sequences()
    {
        var empty = new ListSequencesResponse([], null, false, 50, null);
        var plain = new StringWriter();
        CliOutput.WriteSequenceList(plain, empty, json: false);
        Assert.Equal(["(no sequences)"], Lines(plain));

        var json = new StringWriter();
        CliOutput.WriteSequenceList(json, empty, json: true);
        Assert.Equal("""{"items":[],"hasMore":false,"nextCursor":null}""", json.ToString().Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Control_output_names_the_job_by_ref_only(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteControl(
            w,
            "pause",
            SampleJobRef,
            new PauseJobResponse(SentinelJobId, ControlAction.Applied, JobStatus.Paused, 4),
            json
        );
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Status_output_names_the_job_by_ref_only(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteStatus(w, SampleJobRef, JobStatus.Executing, json);
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DebugRun_output_names_the_job_by_ref_only(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteDebugRun(w, SampleJobRef, nameof(RunOnceStatus.Succeeded), JobStatus.Succeeded, json);
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Snapshot_output_carries_the_ref_and_tenant_name_but_no_internal_id(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteSnapshot(w, SentinelSnapshot(), json);
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString(), SentinelTenantName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Events_output_carries_job_and_worker_refs_but_no_internal_id(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteEvents(w, SampleJobRef, SentinelEventPage(), json);
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString(), SentinelWorkerRef.ToString(), SentinelCursor);
    }

    // The continuation hint is the one place the CLI hands an operator a command to retype, so it has
    // to carry the ref: a hint spelling the internal id would teach the retired addressing form.
    [Fact]
    public void The_events_continuation_hint_carries_the_ref_through_to_the_next_page()
    {
        var w = new StringWriter();
        CliOutput.WriteEvents(w, SampleJobRef, SentinelEventPage(), json: false);
        AssertRefsOnly(w.ToString());
        Assert.Equal(["", $"more events available; next page: jobs events {SampleJobRef} --after {SentinelCursor}"], Lines(w)[^2..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explanation_output_carries_job_and_worker_refs_but_no_internal_id(bool json)
    {
        var w = new StringWriter();
        CliOutput.WriteExplanation(w, SentinelExplanation(), json);
        AssertRefsOnly(w.ToString(), SampleJobRef.ToString(), SentinelWorkerRef.ToString());
    }

    private static GetJobResponse SentinelSnapshot() =>
        new(
            JobId: SentinelJobId,
            JobRef: SampleJobRef,
            Kind: JobKind.Ordinary,
            LineageRootJobId: SentinelLineageRootJobId,
            LineageRootJobRef: SentinelLineageRootJobRef,
            ParentJobId: SentinelParentJobId,
            ParentJobRef: SentinelParentJobRef,
            IdempotencyKey: "invoice-7",
            CorrelationKey: null,
            JobNamespace: "shop",
            JobName: "send-email",
            DefinitionId: SentinelDefinitionId,
            TenantId: SentinelTenantId,
            TenantName: SentinelTenantName,
            Status: JobStatus.Failed,
            Priority: JobPriority.Normal,
            Lane: null,
            BlockedBehindJobId: null,
            BlockedBehindJobRef: null,
            ExecutionNumber: 2,
            FailureCount: 3,
            InputFormatId: 0,
            InputByteLength: null,
            ResultFormatId: 0,
            ResultByteLength: null,
            NextRunAtUtc: null,
            LeasedByWorkerId: SentinelLeasedByWorkerId,
            LeaseExpiresAtUtc: null,
            ConcurrencyKey: null,
            RetentionUntilUtc: null,
            CreatedAtUtc: new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
            ModifiedAtUtc: new DateTime(2026, 6, 11, 8, 0, 0, DateTimeKind.Utc),
            LeasedByWorkerRef: SentinelWorkerRef,
            Version: 3
        );

    private static ListEventsResponse SentinelEventPage() =>
        new(
            [
                new ListEventsItem(
                    EventId: SentinelJobEventId,
                    EventCode: EventCode.JobFailed,
                    CreatedAtUtc: new DateTime(2026, 6, 21, 12, 30, 1, DateTimeKind.Utc),
                    JobNamespace: "shop",
                    Entity: EntityKind.Job,
                    EntityId: SentinelJobId,
                    Subject: SampleJobRef.ToString(),
                    JobName: "send-invoice",
                    JobRef: SampleJobRef,
                    LineageRootJobId: SentinelLineageRootJobId,
                    LineageRootJobRef: SentinelLineageRootJobRef,
                    DefinitionId: SentinelDefinitionId,
                    TenantId: SentinelTenantId,
                    TenantName: SentinelTenantName,
                    WorkerId: SentinelWorkerId,
                    WorkerRef: SentinelWorkerRef,
                    ExecutionNumber: 2,
                    DurationMs: 12,
                    WaitMs: 3,
                    Message: "boom",
                    Actor: null,
                    DetailsText: """{"reason":"unhandled-exception"}"""
                ),
            ],
            NextCursor: SentinelCursor,
            HasMore: true,
            PageSize: 50,
            TotalCount: null
        );

    private static ExplainJobResponse SentinelExplanation(ExplainJobLease? lease = null) =>
        new(
            JobId: SentinelJobId,
            JobRef: SampleJobRef,
            JobNamespace: "payments",
            JobName: "checkout",
            Status: JobStatus.Executing,
            StatusMeaning: JobStatus.Executing.Description,
            Headline: "Executing, but its lease expired 2m ago.",
            ActiveWait: null,
            Lease: lease
                ?? new ExplainJobLease(
                    WorkerId: SentinelWorkerId,
                    WorkerVersion: null,
                    ExpiresAtUtc: new DateTime(2026, 7, 4, 11, 58, 0, DateTimeKind.Utc),
                    Expired: true,
                    WorkerLastSeenAtUtc: new DateTime(2026, 7, 4, 11, 56, 0, DateTimeKind.Utc),
                    WorkerDead: true,
                    RecoveryExpectation: "Recovery should return it to Ready on its next pass.",
                    WorkerRef: SentinelWorkerRef
                ),
            LastExecutedBy: null,
            Steps: [new ExplainJobStep("reserve-stock", StepStatus.Succeeded, "succeeded and will not rerun")],
            StepsHasMore: false,
            Reason: "worker shutdown",
            NextActions: [new ExplainJobAction("cancel", "cancel the job")]
        );
}
