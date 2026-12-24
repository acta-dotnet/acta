using Acta.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// Unit and SQLite end-to-end tests for code-first schedule registration on <see cref="IWorkerBuilder"/>: cron,
/// interval, calendar, typed <c>&lt;TInput&gt;</c>, <see cref="IConfiguration"/> binding, attribute + code mixing,
/// environment gating, conditional orphaning/reactivation, and full startup validation.
/// </summary>
public sealed class CodeScheduleRegistrationTests
{
    private const string Ns = "code-sched";

    private sealed class CodeScheduleManifest : IJobManifest
    {
        private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
        {
            "code-schedule-dto",
            "code-schedule-per-occurrence",
            "code-schedule-mixed",
            "code-schedule-marker",
            "code-schedule-no-ctor",
            "code-schedule-unused",
            "code-schedule-laned",
            "code-schedule-tenant",
            "code-schedule-deadline",
        };

        public static JobDescriptorManifest Descriptors { get; } =
            new(Ns, [.. TestJobsManifest.Descriptors.Descriptors.Where(d => Names.Contains(d.JobName))]);
    }

    [Fact]
    public async Task Cron_interval_typed_and_mixed_schedules_register_and_fire_default_input_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = TempDbPath();
        while (CodeScheduleProbes.SeenBatchSizes.TryDequeue(out _)) { }
        while (CodeScheduleProbes.SeenTags.TryDequeue(out _)) { }

        try
        {
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var end = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

            await using var host = await StartHostAsync(
                dbPath,
                w =>
                {
                    // Cron (6-field with seconds) via typed <TInput> on an unscheduled default-constructible DTO job.
                    w.AddSchedule<CodeScheduleDefaultDto>("every-morning", "0 0 6 * * *", o =>
                    {
                        o.TimeZoneId = "UTC";
                        o.MisfireStrategy = MisfireStrategy.CatchUpOnce;
                        o.Description = "Morning batch";
                    });
                    // Bounded cron schedule verifying StartAtUtc / EndBeforeUtc persistence.
                    w.AddSchedule<CodeScheduleDefaultDto>("bounded-window", "0 7 * * *", o =>
                    {
                        o.StartAtUtc = start;
                        o.EndBeforeUtc = end;
                    });
                    // Interval + PerOccurrence capacity/expiry options via job name.
                    w.AddSchedule("code-schedule-per-occurrence", "every-5m", "5m", o =>
                    {
                        o.TimeZoneId = null; // falls back to UTC
                        o.MaxOutstanding = 3;
                        o.FullBehavior = ScheduleFullBehavior.Skip;
                        o.ExpireAfter = TimeSpan.FromMinutes(10);
                        o.ExpireAction = ScheduleExpireAction.Continue;
                    });
                    // Mixing [Schedule("from-attr")] with code schedule on the same job.
                    w.AddSchedule("code-schedule-mixed", "from-code", "PT15M");
                    // None-format marker record via typed <TInput>.
                    w.AddSchedule<CodeScheduleMarker>("hourly-marker", "@hourly");
                },
                ct: ct
            );

            var dtoSchedule = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "every-morning"), ct);
            Assert.NotNull(dtoSchedule);
            Assert.Equal(ScheduleStatus.Active, dtoSchedule.Status);
            Assert.Equal("0 0 6 * * *", dtoSchedule.Expression);
            Assert.Equal(ScheduleExpressionKind.Cron, dtoSchedule.ExpressionKind);
            Assert.Equal("UTC", dtoSchedule.TimeZoneId);
            Assert.Equal(MisfireStrategy.CatchUpOnce, dtoSchedule.MisfireStrategy);

            var bounded = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "bounded-window"), ct);
            Assert.NotNull(bounded);
            Assert.Equal(start.UtcDateTime, bounded.StartAtUtc);
            Assert.Equal(end.UtcDateTime, bounded.EndBeforeUtc);

            var perOcc = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-per-occurrence", "every-5m"), ct);
            Assert.NotNull(perOcc);
            Assert.Equal(ScheduleExpressionKind.Interval, perOcc.ExpressionKind);
            Assert.Equal("5m", perOcc.Expression);
            Assert.Equal("UTC", perOcc.TimeZoneId);
            Assert.Equal(3, perOcc.MaxOutstanding);
            Assert.Equal(ScheduleFullBehavior.Skip, perOcc.FullBehavior);
            Assert.Equal(600, perOcc.ExpireAfterSeconds);
            Assert.Equal(ScheduleExpireAction.Continue, perOcc.ExpireAction);

            // Both [Schedule] attribute and AddSchedule coexist on code-schedule-mixed (which omits ScheduledDelivery and defaults to PerOccurrence).
            var mixedFromAttr = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-mixed", "from-attr"), ct);
            Assert.NotNull(mixedFromAttr);
            Assert.Equal(ScheduledDelivery.PerOccurrence, mixedFromAttr.ScheduledDelivery);
            Assert.Equal(ScheduledDelivery.Permanent, dtoSchedule.ScheduledDelivery);
            Assert.NotNull(await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-mixed", "from-code"), ct));
            Assert.NotNull(await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-marker", "hourly-marker"), ct));

            // Fire the DTO schedule through admission and verify the handler received new CodeScheduleDefaultDto() (BatchSize = 42).
            await host.ForceScheduleDueAsync(new ScheduleLookup(Ns, "code-schedule-dto", "every-morning"), ct);
            var report = await host.AdmitOnceAsync(Ns, ct);
            Assert.True(report.Admitted >= 1);
            Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(Ns, ct));
            Assert.Contains(42, CodeScheduleProbes.SeenBatchSizes);

            // Trigger the PerOccurrence schedule and verify its default input serialized cleanly on definitions.
            var triggered = await host.Jobs.Schedules.TriggerAsync(
                new ScheduleLookup(Ns, "code-schedule-per-occurrence", "every-5m"),
                "smoke",
                ct
            );
            Assert.Equal(ControlAction.Applied, triggered.Action);
            var done = await host.RunToCompletionAsync(triggered.JobRef!.Value, ct: ct);
            Assert.Equal(JobStatus.Succeeded, done.Status);
            Assert.Contains("nightly", CodeScheduleProbes.SeenTags);

            // Unscheduled default-constructible jobs persist default_input so runtime dynamic schedules can inherit it,
            // and code-declared schedule descriptions persist on the schedules row.
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString);
            await conn.OpenAsync(ct);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    $"SELECT default_input_format_id, default_input FROM {host.Schema}_definitions WHERE definition_name = 'code-schedule-unused'";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal(JobPayloadFormat.Json.Id, reader.GetInt32(0));
                Assert.False(reader.IsDBNull(1));
            }
            await using (var descCmd = conn.CreateCommand())
            {
                descCmd.CommandText = $"SELECT description FROM {host.Schema}_schedules WHERE schedule_name = 'every-morning'";
                Assert.Equal("Morning batch", (string?)await descCmd.ExecuteScalarAsync(ct));
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task Configuration_driven_schedule_orphans_when_omitted_and_reactivates_when_readded()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = TempDbPath();
        try
        {
            var configEnabled = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Jobs:DtoBatch:Enabled"] = "true",
                        ["Jobs:DtoBatch:Cron"] = "0 2 * * *",
                        ["Jobs:DtoBatch:TimeZone"] = "UTC",
                    }
                )
                .Build();

            // Startup 1: schedule enabled from IConfiguration -> Active.
            await using (
                var host1 = await StartHostAsync(
                    dbPath,
                    w =>
                    {
                        if (configEnabled.GetValue<bool>("Jobs:DtoBatch:Enabled"))
                        {
                            w.AddSchedule<CodeScheduleDefaultDto>("config-nightly", configEnabled["Jobs:DtoBatch:Cron"]!, o =>
                                o.TimeZoneId = configEnabled["Jobs:DtoBatch:TimeZone"]
                            );
                        }
                    },
                    ct: ct
                )
            )
            {
                var s1 = await host1.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "config-nightly"), ct);
                Assert.NotNull(s1);
                Assert.Equal(ScheduleStatus.Active, s1.Status);
            }

            // Startup 2: feature flag off -> schedule omitted -> Orphaned.
            await using (var host2 = await StartHostAsync(dbPath, static _ => { }, ct: ct))
            {
                var s2 = await host2.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "config-nightly"), ct);
                Assert.NotNull(s2);
                Assert.Equal(ScheduleStatus.Orphaned, s2.Status);
            }

            // Startup 3: re-enabled with updated cron -> Active again with new expression.
            await using (
                var host3 = await StartHostAsync(dbPath, w => w.AddSchedule<CodeScheduleDefaultDto>("config-nightly", "0 4 * * *"), ct: ct)
            )
            {
                var s3 = await host3.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "config-nightly"), ct);
                Assert.NotNull(s3);
                Assert.Equal(ScheduleStatus.Active, s3.Status);
                Assert.Equal("0 4 * * *", s3.Expression);
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task Calendar_schedules_and_availability_validate_and_register_after_publish()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = TempDbPath();
        const string occurrenceCalendar = """
            {"kind":"business-day","timeZone":"UTC","select":"last","period":"month","time":"16:00"}
            """;
        const string availabilityCalendar = """
            {"kind":"weekly-availability","timeZone":"schedule","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["08:00","18:00"]]}]}
            """;
        try
        {
            // Deploying before the calendar is published fails fast.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                StartHostAsync(dbPath, w => w.AddCalendarSchedule<CodeScheduleDefaultDto>("mid-month", "billing-days"), ct: ct)
            );

            // Publish occurrence and availability calendars through a plain startup, then restart with calendar schedules.
            await using (var seed = await StartHostAsync(dbPath, static _ => { }, ct: ct))
            {
                var occDraft = await seed.Jobs.Calendars.SaveDraftAsync(
                    new CalendarLookup(Ns, "billing-days"),
                    CalendarRole.Occurrence,
                    occurrenceCalendar,
                    ct: ct
                );
                await seed.Jobs.Calendars.PublishAsync(new CalendarLookup(Ns, "billing-days"), occDraft.Version!.Value, ct: ct);

                var availDraft = await seed.Jobs.Calendars.SaveDraftAsync(
                    new CalendarLookup(Ns, "office-hours"),
                    CalendarRole.Availability,
                    availabilityCalendar,
                    ct: ct
                );
                await seed.Jobs.Calendars.PublishAsync(new CalendarLookup(Ns, "office-hours"), availDraft.Version!.Value, ct: ct);
            }

            await using var host = await StartHostAsync(
                dbPath,
                w =>
                {
                    w.AddCalendarSchedule<CodeScheduleDefaultDto>("mid-month", "billing-days", o => o.TimeZoneId = "UTC");
                    w.AddCalendarSchedule("code-schedule-per-occurrence", "mid-month-gated", "billing-days", o =>
                        o.Availability = "office-hours"
                    );
                },
                ct: ct
            );

            var cal = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "mid-month"), ct);
            Assert.NotNull(cal);
            Assert.Equal(ScheduleExpressionKind.Calendar, cal.ExpressionKind);
            Assert.Equal("billing-days", cal.Expression);
            Assert.Equal(ScheduleStatus.Active, cal.Status);

            var gated = await host.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-per-occurrence", "mid-month-gated"), ct);
            Assert.NotNull(gated);
            Assert.Equal("office-hours", gated.AvailabilityCalendarName);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task Environment_gating_registers_only_schedules_active_in_the_current_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = TempDbPath();
        try
        {
            await using (
                var staging = await StartHostAsync(
                    dbPath,
                    w => w.AddSchedule<CodeScheduleDefaultDto>("prod-only", "0 3 * * *", o => o.Environments = ["production"]),
                    environmentName: "staging",
                    ct: ct
                )
            )
            {
                Assert.Null(await staging.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "prod-only"), ct));
            }

            await using (
                var prod = await StartHostAsync(
                    dbPath,
                    w => w.AddSchedule<CodeScheduleDefaultDto>("prod-only", "0 3 * * *", o => o.Environments = ["Production"]),
                    environmentName: "production",
                    ct: ct
                )
            )
            {
                var found = await prod.Jobs.Schedules.GetAsync(new ScheduleLookup(Ns, "code-schedule-dto", "prod-only"), ct);
                Assert.NotNull(found);
                Assert.Equal(ScheduleStatus.Active, found.Status);
            }
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public void A_blank_schedule_description_is_stored_as_none()
    {
        var worker = BuildWorker(w =>
        {
            w.AddSchedule("code-schedule-dto", "blank", "5m", o => o.Description = " ");
            w.AddSchedule("code-schedule-dto", "said", "5m", o => o.Description = "Morning batch");
            w.AddSchedule("code-schedule-dto", "Sched_1042", "5m");
            w.AddSchedule("code-schedule-dto", "1042", "5m");
        });

        Assert.Equal([null, "Morning batch", null, null], worker.Schedules!.Select(s => s.Description));
        Assert.Equal(["blank", "said", "sched_1042", "1042"], worker.Schedules!.Select(s => s.ScheduleName));
    }

    [Fact]
    public void Builder_rejects_invalid_names_expressions_and_options_eagerly()
    {
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("sys.retention", "nightly", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("Bad_Name", "nightly", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "sys.nightly", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "Bad_Sched_", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "_sched", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "-sched", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "sched-", "0 0 * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "nightly", "   ")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "nightly", "* * * *")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "nightly", "0 0 12 * * ? 2026")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "fast", "500ms")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "zero", "0s")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "month", "P1M")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "sub-ms", "PT1.0001S")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddCalendarSchedule("code-schedule-dto", "cal", "sys.bad")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddCalendarSchedule("sys.retention", "cal", "billing-days")));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddCalendarSchedule("code-schedule-dto", "sys.cal", "billing-days")));
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz", "0 0 * * *", o => o.TimeZoneId = "Caf\u00e9"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-ctrl", "5m", o => o.TimeZoneId = "UT\nC"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-nul", "5m", o => o.TimeZoneId = "UTC\0"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-path", "0 0 * * *", o => o.TimeZoneId = "../etc/passwd"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w =>
                w.AddSchedule("code-schedule-dto", "tz-win", "0 0 * * *", o => o.TimeZoneId = "Central European Standard Time")
            )
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-win-est", "5m", o => o.TimeZoneId = "Eastern Standard Time"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-local", "0 0 * * *", o => o.TimeZoneId = "localtime"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "tz-gmt", "0 0 * * *", o => o.TimeZoneId = "GMT"))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "misfire", "0 0 * * *", o => o.MisfireStrategy = (MisfireStrategy)250))
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "max", "0 0 * * *", o => o.MaxOutstanding = 0))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w =>
                w.AddSchedule("code-schedule-dto", "full", "0 0 * * *", o => o.FullBehavior = ScheduleFullBehavior.Unspecified)
            )
        );
        Assert.Throws<ArgumentOutOfRangeException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "exp-zero", "0 0 * * *", o =>
                {
                    o.ExpireAfter = TimeSpan.Zero;
                    o.ExpireAction = ScheduleExpireAction.Continue;
                })));
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "exp-frac", "0 0 * * *", o =>
                {
                    o.ExpireAfter = TimeSpan.FromMilliseconds(1500);
                    o.ExpireAction = ScheduleExpireAction.Continue;
                })));
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "exp-no-action", "0 0 * * *", o => o.ExpireAfter = TimeSpan.FromMinutes(5)))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w =>
                w.AddSchedule("code-schedule-dto", "action-no-exp", "0 0 * * *", o => o.ExpireAction = ScheduleExpireAction.Pause)
            )
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "avail-blank", "0 0 * * *", o => o.Availability = ""))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "avail-sys", "0 0 * * *", o => o.Availability = "sys.office"))
        );
        var bound = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "bounds-equal", "0 0 * * *", o =>
                {
                    o.StartAtUtc = bound;
                    o.EndBeforeUtc = bound;
                })));
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "start-subms", "0 0 * * *", o => o.StartAtUtc = bound.AddTicks(1)))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "end-subms", "0 0 * * *", o => o.EndBeforeUtc = bound.AddTicks(1)))
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w =>
                w.AddSchedule("code-schedule-dto", "desc-long", "0 0 * * *", o =>
                    o.Description = new string('x', TextLimits.ScheduleDescription + 1)
                )
            )
        );
        Assert.Throws<ArgumentException>(() =>
            BuildWorker(w => w.AddSchedule("code-schedule-dto", "env-blank", "0 0 * * *", o => o.Environments = ["production", " "]))
        );
    }

    [Theory]
    [InlineData("61 * * * *")]
    [InlineData("H * * * *")]
    [InlineData("H/15 * * * *")]
    [InlineData("0 H * * *")]
    [InlineData("H * * * * *")]
    public void Builder_refuses_a_cron_that_does_not_parse_naming_its_schedule(string expression)
    {
        var ex = Assert.Throws<ArgumentException>(() => BuildWorker(w => w.AddSchedule("code-schedule-dto", "nightly", expression)));

        Assert.Contains($"'nightly' cron '{expression}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Catalog_collection_rejects_missing_ambiguous_duplicate_and_incompatible_targets()
    {
        // Unknown job name
        var unknownJob = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule("does-not-exist", "nightly", "0 0 * * *"))
        );
        Assert.Contains("does-not-exist", unknownJob.Message, StringComparison.Ordinal);

        // Unmatched <TInput>
        var unknownType = Assert.Throws<InvalidOperationException>(() => Collect(w => w.AddSchedule<Guid>("nightly", "0 0 * * *")));
        Assert.Contains("System.Guid", unknownType.Message, StringComparison.Ordinal);

        // Ambiguous <TInput> across multiple zero-input jobs in the manifest (NoInput)
        var ambiguous = Assert.Throws<InvalidOperationException>(() => Collect(w => w.AddSchedule<NoInput>("nightly", "0 0 * * *")));
        Assert.Contains("code-schedule-mixed", ambiguous.Message, StringComparison.Ordinal);
        Assert.Contains("AddSchedule(jobName", ambiguous.Message, StringComparison.Ordinal);

        // Duplicate across [Schedule] attribute and AddSchedule
        var dupAttr = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule("code-schedule-mixed", "from-attr", "0 1 * * *"))
        );
        Assert.Contains("from-attr", dupAttr.Message, StringComparison.Ordinal);

        // Duplicate across by-name and by-type AddSchedule targeting the same job
        var dupCode = Assert.Throws<InvalidOperationException>(() =>
            Collect(w =>
            {
                w.AddSchedule("code-schedule-dto", "nightly", "0 0 * * *");
                w.AddSchedule<CodeScheduleDefaultDto>("nightly", "0 1 * * *");
            })
        );
        Assert.Contains("nightly", dupCode.Message, StringComparison.Ordinal);

        // Unresolvable IANA timezones on Cron, Calendar, and Availability
        Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule<CodeScheduleDefaultDto>("bad-tz", "0 0 * * *", o => o.TimeZoneId = "Nowhere/Unknown"))
        );
        Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddCalendarSchedule<CodeScheduleDefaultDto>("bad-cal-tz", "billing-days", o => o.TimeZoneId = "Nowhere/Unknown"))
        );
        Assert.Throws<InvalidOperationException>(() => Collect(w => w.AddSchedule<CodeScheduleDefaultDto>("bad-avail-tz", "5m", o =>
                {
                    o.Availability = "office-hours";
                    o.TimeZoneId = "Nowhere/Unknown";
                })));

        // MaxOutstanding > 1 on Permanent delivery
        var permanentCap = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule<CodeScheduleDefaultDto>("too-many", "5m", o => o.MaxOutstanding = 2))
        );
        Assert.Contains("PerOccurrence", permanentCap.Message, StringComparison.Ordinal);

        // Non-default-constructible input
        var noCtor = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule<CodeScheduleNonConstructible>("nightly", "0 0 * * *"))
        );
        Assert.Contains("default-constructed", noCtor.Message, StringComparison.Ordinal);

        // Laned job + schedule
        var laned = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule("code-schedule-laned", "nightly", "0 0 * * *"))
        );
        Assert.Contains("Lane", laned.Message, StringComparison.Ordinal);

        // Tenant-required job + schedule
        var tenant = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule("code-schedule-tenant", "nightly", "0 0 * * *"))
        );
        Assert.Contains("TenantRequirement", tenant.Message, StringComparison.Ordinal);

        // Deadline + Permanent + schedule
        var deadline = Assert.Throws<InvalidOperationException>(() =>
            Collect(w => w.AddSchedule("code-schedule-deadline", "nightly", "0 0 * * *"))
        );
        Assert.Contains("Deadline", deadline.Message, StringComparison.Ordinal);
    }

    private static WorkerRegistration BuildWorker(Action<IWorkerBuilder> configure)
    {
        var builder = new ActaBuilder(new ServiceCollection());
        builder.AddWorker<CodeScheduleManifest>(configure);
        return builder.Workers.Single();
    }

    private static void Collect(Action<IWorkerBuilder> configure) =>
        CatalogRegistrar.CollectDescriptors(BuildWorker(configure), new JobsOptions { Advanced = { RunSystemJobs = true } });

    private static Task<IActaTestHost> StartHostAsync(
        string dbPath,
        Action<IWorkerBuilder> configureWorker,
        string? environmentName = null,
        CancellationToken ct = default
    )
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
        return ActaTestHost.StartAsync(
            (j, _) =>
            {
                j.UseSqlite(o =>
                {
                    o.ConnectionString = connectionString;
                    o.MigrateOnStartup = true;
                });
                j.AddWorker<CodeScheduleManifest>(configureWorker);
            },
            new ActaTestHostOptions
            {
                ConfigureServices = s =>
                    s.Configure<JobsOptions>(o =>
                    {
                        o.Advanced.RunSystemJobs = false;
                        o.EnvironmentName = environmentName;
                    }),
            },
            ct
        );
    }

    private static string TempDbPath() => Path.Combine(Path.GetTempPath(), $"acta-code-sched-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(dbPath))
        {
            File.Delete(dbPath);
        }
    }
}
