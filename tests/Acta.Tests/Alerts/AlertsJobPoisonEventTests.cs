using System.Data.Common;
using Acta.Tests.Context;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Alerts;

public sealed class AlertsJobPoisonEventTests
{
    [Fact]
    public async Task A_malformed_event_is_durably_skipped_and_later_events_project()
    {
        var store = new PoisonAlertStore(deterministicFailure: false, malformedFirstEvent: true);
        var logger = new RecordingLogger();
        var job = CreateJob(store, logger);
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await job.Handle(ctx, ct);

        Assert.Equal([12L], store.RaiseAttempts);
        Assert.Equal(12L, (await ctx.GetVariableAsync<AlertsCursor>(AlertsJob.CursorVariableName)).EventId);
        var skip = await ctx.GetVariableAsync<string>("alerts-skip-11");
        Assert.Contains("namespace=test-ns", skip);
        Assert.Contains("eventId=11", skip);
        Assert.Equal(new PoisonAlertEvent(11, 101, DateTime.UnixEpoch.Ticks, 1), PoisonAlertEvent.Parse("alerts-skip-11", skip));
        Assert.Contains("reason=invalid-event", skip);
        Assert.Contains(LogLevel.Warning, logger.Levels);

        await job.Handle(ctx, ct);
        Assert.Equal([12L], store.RaiseAttempts);
    }

    [Fact]
    public async Task An_event_whose_job_is_gone_is_passed_with_no_skip_record()
    {
        var store = new PoisonAlertStore(deterministicFailure: true);
        var logger = new RecordingLogger();
        var job = CreateJob(store, logger);
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await job.Handle(ctx, ct);

        // Nothing can bring the job back, so a record of the event would only hold the retention floor at it for good.
        Assert.Equal([11L, 12L], store.RaiseAttempts);
        Assert.Equal(12L, (await ctx.GetVariableAsync<AlertsCursor>(AlertsJob.CursorVariableName)).EventId);
        Assert.False(await ctx.ExistsVariableAsync("alerts-skip-11"));
        Assert.DoesNotContain(LogLevel.Warning, logger.Levels);

        await job.Handle(ctx, ct);
        Assert.Equal([11L, 12L], store.RaiseAttempts);
    }

    [Fact]
    public async Task An_event_read_without_its_jobs_ref_is_passed_with_no_raise_and_no_skip_record()
    {
        var store = new PoisonAlertStore(deterministicFailure: false, refGone: true);
        var logger = new RecordingLogger();
        var job = CreateJob(store, logger);
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await job.Handle(ctx, ct);

        // Retention removed the job and kept its event: no ref keys an incident, and no job takes one.
        Assert.Equal([12L], store.RaiseAttempts);
        Assert.Equal(12L, (await ctx.GetVariableAsync<AlertsCursor>(AlertsJob.CursorVariableName)).EventId);
        Assert.False(await ctx.ExistsVariableAsync("alerts-skip-11"));
        Assert.DoesNotContain(LogLevel.Warning, logger.Levels);
    }

    [Fact]
    public async Task Transient_projection_failure_does_not_advance_cursor_or_create_skip()
    {
        var store = new PoisonAlertStore(deterministicFailure: false);
        var job = CreateJob(store, new RecordingLogger());
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TimeoutException>(() => job.Handle(ctx, ct));

        Assert.False(await ctx.ExistsVariableAsync(AlertsJob.CursorVariableName));
        Assert.False(await ctx.ExistsVariableAsync("alerts-skip-11"));
    }

    [Fact]
    public async Task Unrelated_ArgumentException_fails_the_pass_instead_of_being_poison_skipped()
    {
        // An ArgumentException that is NOT the provider's unknown-job shape (different ParamName)
        // is an internal bug, not malformed ledger data: the pass must fail without advancing the
        // cursor or recording a skip, so the event is retried once the bug is fixed.
        var store = new PoisonAlertStore(deterministicFailure: false, failure: new ArgumentException("internal bug", "batchSize"));
        var job = CreateJob(store, new RecordingLogger());
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => job.Handle(ctx, ct));

        Assert.False(await ctx.ExistsVariableAsync(AlertsJob.CursorVariableName));
        Assert.False(await ctx.ExistsVariableAsync("alerts-skip-11"));
    }

    private static AlertsJob CreateJob(PoisonAlertStore store, ILogger<AlertsJob> logger)
    {
        var alerts = store.Lifecycle();
        // The clock reads the epoch plus the real lag, which puts every staged event exactly on the horizon, so
        // this double's subject stays what it is about: which events a raise failure does and does not skip.
        var clock = new FixedClock(DateTime.UnixEpoch + alerts.SafeHorizonLag);
        return new(alerts, clock, channels: null!, transports: null!, Options.Create(new JobsOptions()), logger);
    }

    private sealed class PoisonAlertStore(
        bool deterministicFailure,
        Exception? failure = null,
        bool malformedFirstEvent = false,
        bool refGone = false
    )
    {
        // A channel name no canonicalization accepts makes the stored event itself malformed.
        private readonly AlertableEvent[] Events =
        [
            malformedFirstEvent ? Event(11, 101) with { AlertChannelName = "Not A Channel" }
            : refGone ? Event(11, 101) with { JobRef = null }
            : Event(11, 101),
            Event(12, 102),
        ];

        public List<long> RaiseAttempts { get; } = [];

        /// <summary>The real alert lifecycle over a session that serves the two events and fails the first raise.</summary>
        public AlertsOperations Lifecycle() => new ScriptedSession(call =>
                call.Stem switch
                {
                    // The skip records live in the recording context, not the store, so no replay is due.
                    "GetAlertFloor" => Array.Empty<GetAlertFloorRow>(),
                    "ListAlertableEvents" => Events
                        .Where(e => e.EventId > call.Get(ActaSchema.Sql.CursorEventId))
                        .Take(call.Get(ActaSchema.Sql.AlertBatchSize))
                        .ToArray(),
                    "RaiseAlert" => Raise(call.Get(ActaSchema.Alert.JobId), call.Get(ActaSchema.Sql.SourceExecutionNumber)),
                    "ResolveAlerts" => null,
                    "ListDeliverableAlerts" => Array.Empty<DeliverableAlert>(),
                    _ => throw new NotSupportedException(call.Stem),
                }
            ).Services().GetRequiredService<AlertsOperations>();

        // A deterministic failure is the provider's unknown-job error, which the raise handler maps to the
        // ArgumentException the projection skips.
        private RaiseAlertResponse Raise(long? jobId, long? sourceExecutionNumber)
        {
            RaiseAttempts.Add(jobId == 101 ? 11L : 12L);
            return jobId == 101
                ? throw failure ?? (deterministicFailure ? new UnknownJob() : new TimeoutException("provider timeout"))
                : new RaiseAlertResponse(1, sourceExecutionNumber, Guid.Empty);
        }

        private static AlertableEvent Event(long eventId, long jobId) =>
            new(
                eventId,
                DateTime.UnixEpoch,
                jobId,
                JobRef: Guid.CreateVersion7(),
                JobName: "probe",
                AlertProfile: AlertProfileCode.OnFinalFailure,
                AlertChannelName: null,
                EventCode: EventCode.JobFailed,
                ExecutionNumber: 1,
                EventMessage: "boom",
                DetailsFormatId: JobPayloadFormat.Json.Id,
                Details: EventDetails.Write(("reason", EventReason.UnhandledException)),
                Superseded: false
            );
    }

    private sealed class UnknownJob() : DbException("ACTA:ALERT_UNKNOWN_JOB: 101");

    private sealed class FixedClock(DateTime nowUtc) : IActaClock
    {
        public ValueTask<DateTime> GetUtcNowAsync(CancellationToken ct) => ValueTask.FromResult(nowUtc);
    }

    private sealed class RecordingLogger : ILogger<AlertsJob>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Levels.Add(logLevel);
    }
}
