using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Scheduling;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>A PerOccurrence definition whose every root fails for good and raises automatic alerts.</summary>
public sealed class ScheduleAndAlertNamesManifest : IJobManifest
{
    public const string JobName = "roots-alert";

    public static JobDescriptorManifest Descriptors { get; } =
        new(
            "default",
            [
                PerOccurrenceManifest.Descriptor(
                    JobName,
                    2,
                    ScheduleFullBehaviorCode.Wait,
                    fails: true,
                    alertProfile: AlertProfileCode.OnFailure
                ),
            ]
        );
}

/// <summary>
/// The keys and texts a schedule's roots and their automatic alerts store carry refs and names, never a database id, so a
/// root could move to another database with every stored text unchanged. Jobs and schedules are numbered where their ids
/// have thirteen and ten digits, and an id is matched as a whole number, so a stray one cannot pass for a count, a tick,
/// or a date part.
/// </summary>
[ConformanceSpec(
    "schedule.names-by-ref",
    "A schedule's roots and their alerts store refs, never job or schedule ids",
    Area = "Scheduling",
    Contract = "No key, checkpoint, event or alert text that a schedule's admitted and manual roots or their automatic alerts store holds a job's or a schedule's numeric id."
)]
public sealed class ScheduleAndAlertNamesByRefSpec : ActaRuntimeTestBase<ConformanceFixture, ScheduleAndAlertNamesManifest>
{
    // Under 2^53, so a JSON reader that keeps numbers as doubles reads every planted id exactly.
    private const long PlantedJobId = 7_000_000_000_000;

    // Inside the 32-bit identity, with room for every schedule the run creates after it.
    private const long PlantedScheduleId = 2_000_000_000;

    // The class's own schema keeps the planted identities from every other spec on the servers.
    protected override bool OwnSchema => true;

    private FakeClock Clock { get; set; } = null!;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        Clock = FakeClock.AtRealMinute();
        services.AddSingleton<IActaClock>(Clock);
        base.ConfigureServices(services, testNamespace);
    }

    // The deploy writes the schedule, so both identities move before it.
    protected override async ValueTask BeforeWorkerStartAsync(CancellationToken ct)
    {
        await PlantedIds.PlantAsync(Db, "jobs", "job_id", PlantedJobId, ct);
        await PlantedIds.PlantAsync(Db, "schedules", "schedule_id", PlantedScheduleId, ct);
    }

    [Fact(
        DisplayName = "An admitted root, a manual root, and the alerts their failures raise store no job or schedule id in any key, checkpoint, event text or alert text"
    )]
    public async Task Roots_and_their_alerts_store_no_id_in_any_text()
    {
        var ct = TestContext.Current.CancellationToken;
        const string JobName = ScheduleAndAlertNamesManifest.JobName;
        var definition = await Db.From<DefinitionEntity>()
            .Where(d => d.NamespaceId == NamespaceId && d.DefinitionName == JobName)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(definition);
        var schedule = await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == definition.Id).SingleOrDefaultAsync(ct);
        Assert.NotNull(schedule);
        Assert.True(schedule.Id >= PlantedScheduleId, $"schedule {schedule.Id} was not planted at {PlantedScheduleId} or past it");
        var occurrence = (await Db.From<ScheduleStateEntity>().Where(s => s.Id == schedule.Id).SingleOrDefaultAsync(ct))!
            .NextOccurrenceAtUtc!
            .Value;

        Clock.AdvanceTo(occurrence);
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
        var lookup = new ScheduleLookup(TestNamespace, JobName, schedule.ScheduleName);
        Assert.Equal(ControlAction.Applied, (await Jobs.Schedules.TriggerAsync(lookup, ct: ct)).Action);
        var roots = (await Db.From<JobEntity>().Where(j => j.ScheduleId == schedule.Id).ToListAsync(ct)).InStampOrder().ToList();
        Assert.Equal(2, roots.Count);
        Assert.All(roots, j =>
            Assert.True(PlantedIds.HasDigitsOf(j.Id, PlantedJobId), $"job {j.Id} lacks the digits of the planted {PlantedJobId}")
        );
        foreach (var root in roots)
        {
            Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(root.Id, ct));
        }
        await AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, roots[0].Id, options: null, drain: null, ct);

        var rootIds = roots.Select(j => j.Id).ToList();
        long definitionEntityId = definition.Id;
        var checkpoints = await Db.From<CheckpointEntity>().Where(c => rootIds.Contains(c.JobId)).ToListAsync(ct);
        var events = (
            await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && rootIds.Contains(e.EntityId)).ToListAsync(ct)
        )
            .Concat(
                await Db.From<EventEntity>()
                    .Where(e => e.EntityCode == EntityCode.Definition && e.EntityId == definitionEntityId)
                    .ToListAsync(ct)
            )
            .ToList();
        var alerts = await Db.From<AlertEntity>().Where(a => a.NamespaceId == NamespaceId).ToListAsync(ct);

        var texts = new List<(string Where, string Text)>();
        foreach (var j in roots)
        {
            texts.AddRange(
                new[] { j.IdempotencyKey, j.CorrelationKey, j.ConcurrencyKey }.OfType<string>().Select(k => ($"key of {j.Id}", k))
            );
        }
        foreach (var c in checkpoints)
        {
            texts.Add(($"checkpoint name on {c.JobId}", c.CheckpointName));
            if (c.Value is { } value)
            {
                texts.Add(($"checkpoint {c.CheckpointName} value", Encoding.UTF8.GetString(value)));
            }
        }
        foreach (var e in events)
        {
            texts.AddRange(
                new[] { e.EventMessage, e.Details is null ? null : Encoding.UTF8.GetString(e.Details) }
                    .OfType<string>()
                    .Select(t => ($"{e.EventCode} on {e.EntityId}", t))
            );
        }
        foreach (var a in alerts)
        {
            texts.AddRange(new[] { a.DeduplicationKey, a.Title, a.AlertMessage }.OfType<string>().Select(t => ($"alert {a.Kind}", t)));
        }

        var ids = rootIds.Append(schedule.Id).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
        var strays = texts
            .Where(t => ids.Any(id => Regex.IsMatch(t.Text, $"(?<![0-9]){id}(?![0-9])")))
            .Select(t => $"{t.Where}: {t.Text}")
            .ToList();
        Assert.True(strays.Count == 0, "stored texts hold a job or schedule id:\n" + string.Join("\n", strays));

        // The admitted root is keyed by its job, schedule and instant, the manual one by its firing, and each failure's
        // incident by the root's ref.
        Assert.Equal(ScheduleAdmitter.OccurrenceKey(JobName, schedule.ScheduleName, occurrence), roots[0].IdempotencyKey);
        var manualFiring = Assert.Single(checkpoints, c => c.JobId == roots[1].Id && c.Kind == CheckpointKindCode.Firing);
        Assert.Equal(TriggerScheduleHandler.ManualKey(FiringEnvelope.FromJson(manualFiring.Value)!.FiringId), roots[1].IdempotencyKey);
        Assert.All(roots, root =>
            Assert.Contains(alerts, a =>
                a.JobId == root.Id
                && a.DeduplicationKey == AlertsJob.AutomaticKey(root.JobRef, AlertKindCode.FinalFailure, EventReason.UnhandledException)
            )
        );
    }
}
