using Acta.Tests.Context;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Alerts;

public sealed class AlertsJobReplayTests
{
    [Fact]
    public async Task Every_skip_is_read_and_replayed_in_event_order()
    {
        var events = Enumerable.Range(1, 150).Select(i => Event(i, AlertProfileCode.OnFinalFailure)).ToArray();
        var attempts = new List<long>();
        using var services = Session(events, attempts).Services();
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;
        foreach (var e in events)
        {
            await ctx.SetVariableAsync(Skip(e).VariableName, Skip(e).Record("test-ns", "invalid-event", "ArgumentException", "staged"));
        }

        var alerts = services.GetRequiredService<AlertsOperations>();
        Assert.Equal(150, (await alerts.GetAlertFloorAsync(ctx.NamespaceId, ct)).Poison.Count);
        await Job(alerts).Handle(ctx, ct);

        Assert.Equal(events.Select(e => e.EventId), attempts);
        foreach (var e in events)
        {
            Assert.False(await ctx.ExistsVariableAsync(Skip(e).VariableName));
        }
    }

    // None raises nothing, and neither does a profile a newer Acta wrote, which reads back as Unspecified.
    [Theory]
    [InlineData(AlertProfileCode.None)]
    [InlineData(AlertProfileCode.Unspecified)]
    public async Task A_profile_that_raises_nothing_disposes_of_skip_without_decoding_details(AlertProfileCode profile)
    {
        var e = Event(11, profile) with { Details = [0xff] };
        var attempts = new List<long>();
        using var services = Session([e], attempts).Services();
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;
        await ctx.SetVariableAsync(Skip(e).VariableName, "staged");

        await Job(services.GetRequiredService<AlertsOperations>()).Handle(ctx, ct);

        Assert.Empty(attempts);
        Assert.False(await ctx.ExistsVariableAsync(Skip(e).VariableName));
    }

    [Fact]
    public async Task An_exhausted_budget_leaves_unprocessed_skips_for_the_next_pass()
    {
        var e = Event(11, AlertProfileCode.OnFinalFailure);
        var attempts = new List<long>();
        using var services = Session([e], attempts).Services();
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;
        await ctx.SetVariableAsync(Skip(e).VariableName, "staged");
        var alerts = services.GetRequiredService<AlertsOperations>();
        var job = new AlertsJob(alerts, new FixedClock(), channels: null!, transports: null!, Options.Create(new JobsOptions()))
        {
            Drain = AlertsJob.DefaultDrain with { TimeBudget = TimeSpan.Zero },
        };

        await job.Handle(ctx, ct);

        Assert.Empty(attempts);
        Assert.True(await ctx.ExistsVariableAsync(Skip(e).VariableName));
    }

    private static ScriptedSession Session(AlertableEvent[] events, List<long> attempts) =>
        new(call =>
        {
            switch (call.Stem)
            {
                case "GetAlertFloor":
                    return events
                        .OrderBy(e => Skip(e).VariableName, StringComparer.Ordinal)
                        .Select(e => new GetAlertFloorRow(
                            Skip(e).VariableName,
                            JobPayloadFormat.Json.Id,
                            JobPayload.Json(Skip(e).Record("test-ns", "invalid-event", "ArgumentException", "staged")).Data.ToArray()
                        ))
                        .ToArray();
                case "ListPoisonAlertEvents":
                    return events;
                case "ListAlertableEvents":
                    return Array.Empty<AlertableEvent>();
                case "ListDeliverableAlerts":
                    return Array.Empty<DeliverableAlert>();
                case "RaiseAlert":
                    var id = call.Get(ActaSchema.Sql.SourceExecutionNumber);
                    attempts.Add(id!.Value);
                    return new RaiseAlertResponse(1, id, Guid.Empty);
                case "ResolveAlerts":
                    return null;
                default:
                    throw new NotSupportedException(call.Stem);
            }
        });

    private static PoisonAlertEvent Skip(AlertableEvent e) => new(e.EventId, e.JobId, e.CreatedAtUtc.Ticks, e.ExecutionNumber);

    private static AlertableEvent Event(long id, AlertProfileCode profile) =>
        new(
            id,
            DateTime.UnixEpoch,
            id + 100,
            Guid.CreateVersion7(),
            "probe",
            profile,
            null,
            EventCode.JobFailed,
            id,
            "boom",
            JobPayloadFormat.Json.Id,
            EventDetails.Write(("reason", EventReason.UnhandledException)),
            false
        );

    private static AlertsJob Job(AlertsOperations alerts) =>
        new(alerts, new FixedClock(), channels: null!, transports: null!, Options.Create(new JobsOptions()));

    private sealed class FixedClock : IActaClock
    {
        public ValueTask<DateTime> GetUtcNowAsync(CancellationToken ct) => ValueTask.FromResult(DateTime.UtcNow);
    }
}
