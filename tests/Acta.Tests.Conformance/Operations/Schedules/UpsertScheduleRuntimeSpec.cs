using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>
/// End-to-end runtime conformance for typed <see cref="ISchedules.UpsertAsync{TInput}"/>,
/// <see cref="ISchedules.UpsertCalendarAsync{TInput}"/>, and <see cref="ISchedules.RemoveAsync{TInput}"/>: resolves
/// routes from <see cref="IJobRouteRegistry"/>, serializes typed input through <see cref="IJobPayloadSerializer"/>,
/// executes admitted and triggered firings on the real worker loop, and delivers the typed input and tenant to the handler.
/// </summary>
[ConformanceSpec(
    "schedule.upsert-typed-runtime",
    "Typed ISchedules upsert executes with serialized input and tenant",
    Area = "Scheduling",
    Contract = "Typed ISchedules upsert and remove route by input type, serialize payloads, and deliver input and tenant to the worker."
)]
[Deploys("dynamic-report")]
public sealed class UpsertScheduleRuntimeSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<UpsertScheduleRuntimeSpec>>
{
    private ISchedules Schedules => Jobs.Schedules;
    private ICalendars Calendars => Jobs.Calendars;

    [Fact(
        DisplayName = "Typed UpsertAsync<TInput> serializes input, runs on the worker with tenant, and cleans up with RemoveAsync<TInput>"
    )]
    public async Task Typed_upsert_executes_with_input_and_tenant_and_removes_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Unique("eu-tenant");
        await Jobs.Tenants.RegisterAsync(tenant, ct: ct);
        var scheduleName = Unique("report");

        var upserted = await Schedules.UpsertAsync(
            scheduleName,
            new DynamicReportInput("eu-central"),
            "*/5 * * * *",
            o =>
            {
                o.TenantName = tenant;
                o.TimeZoneId = "UTC";
                o.Description = "EU report";
                o.ReasonMessage = "provisioned";
            },
            ct
        );

        Assert.Equal(ControlAction.Applied, upserted.Action);
        Assert.True(upserted.Created);

        var lookup = new ScheduleLookup(TestNamespace, "dynamic-report", scheduleName);
        var triggered = await Schedules.TriggerAsync(lookup, ct: ct);
        Assert.Equal(ControlAction.Applied, triggered.Action);
        Assert.NotNull(triggered.JobRef);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(TestNamespace, ct));

        var outcome = await Jobs.WaitAsync<DynamicReportOutcome>(JobLookup.ByRef(triggered.JobRef.Value), TimeSpan.FromSeconds(15), ct);
        var result = outcome.ValueOrThrow();
        Assert.Equal("eu-central", result.Region);
        Assert.Equal(tenant, result.Tenant);

        var removed = await Schedules.RemoveAsync<DynamicReportInput>(scheduleName, "decommissioned", ct);
        Assert.Equal(ControlAction.Applied, removed.Action);
        Assert.Null(await Schedules.GetAsync(lookup, ct));
    }

    [Fact(DisplayName = "Typed UpsertCalendarAsync<TInput> binds a published occurrence calendar")]
    public async Task Typed_calendar_upsert_binds_published_calendar()
    {
        var ct = TestContext.Current.CancellationToken;
        var calName = Unique("typed-cal");
        var cal = new CalendarLookup(TestNamespace, calName);
        var draft = await Calendars.SaveDraftAsync(
            cal,
            CalendarRoleCode.Occurrence,
            """{"kind":"daily-local-time","timeZone":"UTC","times":["10:00"]}""",
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, (await Calendars.PublishAsync(cal, draft.Version!.Value, ct: ct)).Action);

        var scheduleName = Unique("cal-report");
        var upserted = await Schedules.UpsertCalendarAsync(
            scheduleName,
            new DynamicReportInput("us-east"),
            calName,
            o => o.TimeZoneId = "UTC",
            ct
        );
        Assert.Equal(ControlAction.Applied, upserted.Action);
        Assert.True(upserted.Created);

        var read = await Schedules.GetAsync(new ScheduleLookup(TestNamespace, "dynamic-report", scheduleName), ct);
        Assert.NotNull(read);
        Assert.Equal(ScheduleExpressionKindCode.Calendar, read.ExpressionKind);
        Assert.Equal(calName, read.Expression);
        Assert.Contains("us-east", read.InputText, StringComparison.Ordinal);

        Assert.Equal(ControlAction.Applied, (await Schedules.RemoveAsync<DynamicReportInput>(scheduleName, ct: ct)).Action);
    }
}
