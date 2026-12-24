using System.Collections.Immutable;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// A worker combines the framework manifest plus every registered module into one namespace catalog.
/// The generator only checks duplicate job names inside each generated manifest, so the combined set
/// must be validated before any catalog write; a collision would otherwise register last-writer-wins
/// and dispatch an arbitrary one of the colliding handlers.
/// </summary>
public sealed class WorkerCatalogValidationTests
{
    [Fact]
    public void A_job_name_declared_by_two_manifests_fails_startup_naming_both_handlers()
    {
        var descriptors = ImmutableArray.Create(
            Descriptor("send-receipt", typeof(HandlerA)),
            Descriptor("send-receipt", typeof(HandlerB)),
            Descriptor("unrelated", typeof(HandlerA))
        );

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateUniqueJobNames(descriptors));

        Assert.Contains("send-receipt", ex.Message);
        Assert.Contains(typeof(HandlerA).FullName!, ex.Message);
        Assert.Contains(typeof(HandlerB).FullName!, ex.Message);
        Assert.DoesNotContain("unrelated", ex.Message);
    }

    [Fact]
    public void Unique_job_names_pass()
    {
        var descriptors = ImmutableArray.Create(Descriptor("job-one", typeof(HandlerA)), Descriptor("job-two", typeof(HandlerB)));

        CatalogRegistrar.ValidateUniqueJobNames(descriptors);
    }

    [Fact]
    public void A_claiming_worker_with_zero_descriptors_fails_startup()
    {
        // A module-less worker with framework jobs disabled would claim namespace jobs it can never
        // dispatch; the claimed rows would rot until lease recovery.
        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateHasDescriptors("billing", []));

        Assert.Contains("billing", ex.Message);
    }

    [Fact]
    public void A_worker_with_at_least_one_descriptor_passes()
    {
        CatalogRegistrar.ValidateHasDescriptors("billing", [Descriptor("job-one", typeof(HandlerA))]);
    }

    [Fact]
    public void A_per_occurrence_definition_with_a_deadline_passes()
    {
        // Each per-occurrence root is a new job, so its deadline counts from its admission.
        var perOccurrence = Descriptor("hourly-report", typeof(HandlerA)) with
        {
            DeadlineSeconds = 1800,
            ScheduledDelivery = ScheduledDelivery.PerOccurrence,
            Schedules =
            [
                new ScheduleDescriptor(
                    "hourly-report",
                    "default",
                    "0 * * * *",
                    TimeZoneId: null,
                    MisfireStrategy.Skip,
                    ScheduleExpressionKind.Cron,
                    Description: null,
                    Environments: []
                ),
            ],
        };

        CatalogRegistrar.ValidateDeadlineRequirements([perOccurrence]);
    }

    [Fact]
    public void A_scheduled_definition_with_a_deadline_fails_startup()
    {
        // A deadline anchors to job creation and a permanent job's row lives forever, so a Strict
        // deadline would terminally cancel it the first time it is claimed past that anchor.
        var scheduled = Descriptor("nightly", typeof(HandlerA)) with
        {
            DeadlineSeconds = 1800,
            Schedules =
            [
                new ScheduleDescriptor(
                    "nightly",
                    "default",
                    "0 0 * * *",
                    TimeZoneId: null,
                    MisfireStrategy.Skip,
                    ScheduleExpressionKind.Cron,
                    Description: null,
                    Environments: []
                ),
            ],
        };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateDeadlineRequirements([scheduled]));

        Assert.Contains("nightly", ex.Message);
        Assert.Contains("Deadline", ex.Message);
    }

    [Fact]
    public void A_deadline_without_schedules_and_a_schedule_without_a_deadline_pass()
    {
        var oneShot = Descriptor("one-shot", typeof(HandlerA)) with { DeadlineSeconds = 1800 };
        var scheduled = Descriptor("nightly", typeof(HandlerB)) with
        {
            Schedules =
            [
                new ScheduleDescriptor(
                    "nightly",
                    "default",
                    "0 0 * * *",
                    TimeZoneId: null,
                    MisfireStrategy.Skip,
                    ScheduleExpressionKind.Cron,
                    Description: null,
                    Environments: []
                ),
            ],
        };

        CatalogRegistrar.ValidateDeadlineRequirements([oneShot, scheduled]);
    }

    [Theory]
    [InlineData("ExpressionKind")]
    [InlineData("MisfireStrategy")]
    [InlineData("FullBehavior")]
    [InlineData("ExpireAction")]
    public void A_hand_built_schedule_with_a_code_outside_its_family_fails_startup(string member)
    {
        // Each would be stored as a code no admission pass lists, so the schedule would never fire and nothing would say so.
        var hourly = Hourly("year-end", "push");
        var schedule = member switch
        {
            "ExpressionKind" => hourly with { ExpressionKind = ScheduleExpressionKind.Unspecified },
            "MisfireStrategy" => hourly with { MisfireStrategy = (MisfireStrategy)250 },
            "FullBehavior" => hourly with { FullBehavior = ScheduleFullBehavior.Unspecified },
            _ => hourly with { ExpireAfterSeconds = 3600, ExpireAction = ScheduleExpireAction.Unspecified },
        };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [schedule] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleDeclarations([built]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains(member, ex.Message);
    }

    [Fact]
    public void A_hand_built_schedule_that_expires_after_no_time_fails_startup()
    {
        var expiring = Hourly("year-end", "push") with { ExpireAfterSeconds = 0, ExpireAction = ScheduleExpireAction.Continue };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [expiring] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleDeclarations([built]));

        Assert.Contains("ExpireAfterSeconds 0, which must be positive", ex.Message);
    }

    [Fact]
    public void A_hand_built_schedule_without_an_expiry_needs_no_expire_action()
    {
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [Hourly("year-end", "push")] };

        CatalogRegistrar.ValidateScheduleDeclarations([built]);
    }

    [Fact]
    public void A_hand_built_interval_that_does_not_parse_fails_startup_naming_its_schedule()
    {
        var every = Hourly("year-end", "push") with { ExpressionKind = ScheduleExpressionKind.Interval, Expression = "P1M" };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [every] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleDeclarations([built]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains("'P1M'", ex.Message);
    }

    [Theory]
    [InlineData("61 * * * *")]
    [InlineData("H * * * *")]
    [InlineData("H/15 * * * *")]
    [InlineData("0 H * * *")]
    [InlineData("H * * * * *")]
    public void A_hand_built_cron_that_does_not_parse_fails_startup_naming_its_schedule(string expression)
    {
        var tick = Hourly("year-end", "push") with { Expression = expression };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [tick] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleDeclarations([built]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains($"'{expression}'", ex.Message);
    }

    [Fact]
    public void A_hand_built_interval_under_an_availability_calendar_in_an_unknown_zone_fails_startup()
    {
        var every = Hourly("year-end", "push") with
        {
            ExpressionKind = ScheduleExpressionKind.Interval,
            Expression = "PT5M",
            TimeZoneId = "Nowhere/Unknown",
            AvailabilityCalendarName = "office-hours",
        };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [every] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleTimeZones([built]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains("Nowhere/Unknown", ex.Message);
    }

    [Fact]
    public void A_zone_id_outside_ascii_fails_startup_on_an_interval_too()
    {
        var every = Hourly("year-end", "push") with
        {
            ExpressionKind = ScheduleExpressionKind.Interval,
            Expression = "PT5M",
            TimeZoneId = "Café",
        };
        var built = Descriptor("year-end", typeof(HandlerA)) with { Schedules = [every] };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleTimeZones([built]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains("outside ASCII", ex.Message);
    }

    [Theory]
    [InlineData("Central European Standard Time")]
    [InlineData("Eastern Standard Time")]
    [InlineData("localtime")]
    [InlineData("GMT")]
    [InlineData("../etc/passwd")]
    public void A_non_iana_time_zone_id_fails_startup_on_cron_and_interval(string timeZoneId)
    {
        var cron = Hourly("year-end", "cron-push") with { TimeZoneId = timeZoneId };
        var interval = Hourly("year-end", "interval-push") with
        {
            ExpressionKind = ScheduleExpressionKind.Interval,
            Expression = "PT5M",
            TimeZoneId = timeZoneId,
        };

        var cronEx = Assert.Throws<InvalidOperationException>(() =>
            CatalogRegistrar.ValidateScheduleTimeZones([Descriptor("year-end", typeof(HandlerA)) with { Schedules = [cron] }])
        );
        var intervalEx = Assert.Throws<InvalidOperationException>(() =>
            CatalogRegistrar.ValidateScheduleTimeZones([Descriptor("year-end", typeof(HandlerA)) with { Schedules = [interval] }])
        );

        Assert.Contains("IANA", cronEx.Message);
        Assert.Contains("IANA", intervalEx.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("UTC")]
    [InlineData("Europe/Ljubljana")]
    [InlineData("America/New_York")]
    [InlineData("Etc/GMT+5")]
    public void A_blank_utc_or_iana_time_zone_id_passes_startup(string? timeZoneId)
    {
        var schedule = Hourly("year-end", "push") with { TimeZoneId = timeZoneId };
        CatalogRegistrar.ValidateScheduleTimeZones([Descriptor("year-end", typeof(HandlerA)) with { Schedules = [schedule] }]);
    }

    [Fact]
    public void A_hand_built_schedule_bound_that_is_not_utc_fails_startup()
    {
        var local = new DateTime(2027, 12, 1, 0, 0, 0, DateTimeKind.Local);
        var bounded = Descriptor("year-end", typeof(HandlerA)) with
        {
            Schedules = [Hourly("year-end", "push") with { StartAtUtc = local }],
        };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleBounds([bounded]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains("StartAtUtc of kind Local", ex.Message);
    }

    [Fact]
    public void A_hand_built_schedule_whose_start_is_not_before_its_end_fails_startup()
    {
        var bounded = Descriptor("year-end", typeof(HandlerA)) with
        {
            Schedules =
            [
                Hourly("year-end", "push") with
                {
                    StartAtUtc = new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    EndBeforeUtc = new DateTime(2027, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                },
            ],
        };

        var ex = Assert.Throws<InvalidOperationException>(() => CatalogRegistrar.ValidateScheduleBounds([bounded]));

        Assert.Contains("'push'", ex.Message);
        Assert.Contains("2028-01-01T00:00:00.0000000Z", ex.Message);
        Assert.Contains("2027-12-01T00:00:00.0000000Z", ex.Message);
    }

    [Fact]
    public void Utc_bounds_with_the_start_first_and_a_single_bound_pass()
    {
        var start = new DateTime(2027, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var bounded = Descriptor("year-end", typeof(HandlerA)) with
        {
            Schedules =
            [
                Hourly("year-end", "push") with
                {
                    StartAtUtc = start,
                    EndBeforeUtc = start.AddMonths(1),
                },
                Hourly("year-end", "open-ended") with
                {
                    StartAtUtc = start,
                },
            ],
        };

        CatalogRegistrar.ValidateScheduleBounds([bounded]);
    }

    [Fact]
    public void A_definition_declaring_another_delivery_than_it_registered_fails_startup_naming_a_new_job_name()
    {
        var changed = Descriptor("nightly", typeof(HandlerA)) with { ScheduledDelivery = ScheduledDelivery.PerOccurrence };
        var unchanged = Descriptor("hourly", typeof(HandlerB));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            CatalogRegistrar.ValidateScheduledDelivery(
                "billing",
                [changed, unchanged],
                [Stored("nightly", ScheduledDelivery.Permanent), Stored("hourly", ScheduledDelivery.Permanent)]
            )
        );

        Assert.Contains("nightly", ex.Message);
        Assert.Contains("new job name", ex.Message);
        Assert.DoesNotContain("hourly", ex.Message);
    }

    [Fact]
    public void A_definition_keeping_its_delivery_or_registering_for_the_first_time_passes()
    {
        var kept = Descriptor("nightly", typeof(HandlerA)) with { ScheduledDelivery = ScheduledDelivery.PerOccurrence };
        var fresh = Descriptor("hourly", typeof(HandlerB)) with { ScheduledDelivery = ScheduledDelivery.PerOccurrence };

        CatalogRegistrar.ValidateScheduledDelivery("billing", [kept, fresh], [Stored("nightly", ScheduledDelivery.PerOccurrence)]);
    }

    private static StoredDefinitionContract Stored(string name, ScheduledDelivery delivery) =>
        new(
            DefinitionName: name,
            Contract: new DefinitionContract(
                "Input",
                null,
                JobPayloadFormat.None.Id,
                JobPayloadFormat.None.Name,
                0,
                JobPayloadFormat.NoneName
            ),
            DefinitionId: 1,
            DefinitionHash: "hash",
            Status: DefinitionStatus.Active,
            Effective: new EffectiveJobPolicy(
                JobPriority.Normal,
                MaxAttempts: 1,
                ConcurrencyLimit: null,
                RateLimit: null,
                RateName: null,
                Backoff: JobDefinitionRegistration.DefaultBackoffExpression,
                ExecutionTimeoutSeconds: JobDefinitionRegistration.DefaultExecutionTimeoutSeconds,
                DeadlineSeconds: 0,
                DeadlineBehavior: DeadlineBehavior.Strict,
                RetentionSeconds: 3600,
                EventRecording: EventRecording.Audit,
                AlertProfile: AlertProfile.None,
                FiringFailurePolicy: FiringFailurePolicy.Continue,
                ScheduledDelivery: delivery,
                AlertChannelName: null,
                RunbookUrl: null
            )
        );

    private static ScheduleDescriptor Hourly(string jobName, string scheduleName) =>
        new(
            jobName,
            scheduleName,
            "0 * * * *",
            TimeZoneId: null,
            MisfireStrategy.Skip,
            ScheduleExpressionKind.Cron,
            Description: null,
            Environments: []
        );

    private sealed class HandlerA;

    private sealed class HandlerB;

    private static JobDescriptor Descriptor(string name, Type handlerType) =>
        new(
            JobName: name,
            HandlerType: handlerType,
            MethodName: "Run",
            InputType: typeof(object),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriority.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Invoker: static async (_, _, _, _) =>
            {
                await Task.CompletedTask;
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: static (_, _) => new object(),
            SerializeResult: null
        );
}
