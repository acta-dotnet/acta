using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Acta.Tests.Contracts;

public sealed class PersistedCodeContractTests
{
    private const string ExpectedContract = """
        AlertDeliveryStatus.Unspecified=0|unspecified
        AlertDeliveryStatus.Pending=10|pending
        AlertDeliveryStatus.Retrying=20|retrying
        AlertDeliveryStatus.Delivered=100|delivered
        AlertDeliveryStatus.Suppressed=150|suppressed
        AlertDeliveryStatus.Failed=200|failed
        AlertKind.Unspecified=0|unspecified
        AlertKind.FirstFailure=10|first-failure
        AlertKind.ThresholdReached=20|threshold-reached
        AlertKind.FinalFailure=30|final-failure
        AlertKind.Manual=40|manual
        AlertKind.Condition=50|condition
        AlertSeverity.Unspecified=0|unspecified
        AlertSeverity.Info=10|info
        AlertSeverity.Warning=20|warning
        AlertSeverity.Error=30|error
        AlertSeverity.Critical=40|critical
        AlertProfile.Unspecified=0|unspecified
        AlertProfile.None=10|none
        AlertProfile.OnFailure=20|on-failure
        AlertProfile.Info=30|info
        AlertProfile.OnFinalFailure=40|on-final-failure
        AlertProfile.Critical=50|critical
        DefinitionStatus.Unspecified=0|unspecified
        DefinitionStatus.Active=10|active
        DefinitionStatus.Retired=240|retired
        EventCode.Unspecified=0|unspecified
        EventCode.AlertAcknowledged=1|alert.acknowledged
        EventCode.AlertResolved=2|alert.resolved
        EventCode.CalendarArchived=3|calendar.archived
        EventCode.CalendarDraftSaved=4|calendar.draft-saved
        EventCode.CalendarPublished=5|calendar.published
        EventCode.DefinitionOverridesUpdated=6|definition.overrides-updated
        EventCode.DefinitionRetired=7|definition.retired
        EventCode.JobCancelled=8|job.cancelled
        EventCode.JobExecutionFailed=9|job.execution-failed
        EventCode.JobExecutionOrphaned=10|job.execution-orphaned
        EventCode.JobExecutionSucceeded=11|job.execution-succeeded
        EventCode.JobExecutionYielded=12|job.execution-yielded
        EventCode.JobFailed=13|job.failed
        EventCode.JobInputUpdated=14|job.input-updated
        EventCode.JobNoteRecorded=15|job.note-recorded
        EventCode.JobPaused=16|job.paused
        EventCode.JobReprioritized=17|job.reprioritized
        EventCode.JobRescheduled=18|job.rescheduled
        EventCode.JobRestarted=19|job.restarted
        EventCode.JobResumed=20|job.resumed
        EventCode.JobSignalCleared=21|job.signal-cleared
        EventCode.JobSignalRaised=22|job.signal-raised
        EventCode.JobSlept=23|job.slept
        EventCode.JobStateReset=24|job.state-reset
        EventCode.JobSuspended=25|job.suspended
        EventCode.JobWaitExpired=26|job.wait-expired
        EventCode.NamespaceDeployed=27|namespace.deployed
        EventCode.NamespaceResumed=28|namespace.resumed
        EventCode.NamespaceSuspended=29|namespace.suspended
        EventCode.NamespaceUpdated=30|namespace.updated
        EventCode.OutboxDiscarded=31|outbox.discarded
        EventCode.OutboxRequeued=32|outbox.requeued
        EventCode.ScheduleAdmitted=33|schedule.admitted
        EventCode.ScheduleEvaluationFailed=34|schedule.evaluation-failed
        EventCode.ScheduleOrphaned=35|schedule.orphaned
        EventCode.SchedulePauseExpired=36|schedule.pause-expired
        EventCode.SchedulePaused=37|schedule.paused
        EventCode.ScheduleResumed=39|schedule.resumed
        EventCode.ScheduleRetimed=40|schedule.retimed
        EventCode.ScheduleSkipped=41|schedule.skipped
        EventCode.ScheduleTriggered=42|schedule.triggered
        EventCode.ScheduleUpserted=43|schedule.upserted
        EventCode.ScheduleRemoved=38|schedule.removed
        EventCode.TenantResumed=44|tenant.resumed
        EventCode.TenantSuspended=45|tenant.suspended
        EventCode.TenantUpdated=46|tenant.updated
        EventCode.WorkerDied=47|worker.died
        EventCode.WorkerStarted=48|worker.started
        EventCode.WorkerStopped=49|worker.stopped
        CheckpointKind.Unspecified=0|unspecified
        CheckpointKind.Variable=10|variable
        CheckpointKind.Signal=20|signal
        CheckpointKind.Timer=30|timer
        CheckpointKind.Progress=40|progress
        CheckpointKind.Child=50|child
        CheckpointKind.Firing=60|firing
        CheckpointKind.Reset=70|reset
        CheckpointStatus.Unspecified=0|unspecified
        CheckpointStatus.Pending=10|pending
        CheckpointStatus.Succeeded=100|succeeded
        CheckpointStatus.Set=110|set
        CheckpointStatus.Consumed=120|consumed
        CheckpointStatus.Expired=150|expired
        CheckpointStatus.Failed=200|failed
        CheckpointStatus.Cancelled=220|cancelled
        StepStatus.Unspecified=0|unspecified
        StepStatus.Pending=10|pending
        StepStatus.Succeeded=100|succeeded
        StepStatus.Failed=200|failed
        StepStatus.Interrupted=230|interrupted
        DeadlineBehavior.Unspecified=0|unspecified
        DeadlineBehavior.Strict=10|strict
        DeadlineBehavior.Advisory=20|advisory
        EventRecording.Unspecified=0|unspecified
        EventRecording.Failures=10|failures
        EventRecording.Audit=20|audit
        FiringFailurePolicy.Unspecified=0|unspecified
        FiringFailurePolicy.Continue=10|continue
        FiringFailurePolicy.Pause=20|pause
        JobKind.Unspecified=0|unspecified
        JobKind.Ordinary=10|ordinary
        JobKind.Permanent=20|permanent
        JobKind.Occurrence=30|occurrence
        JobPriority.Unspecified=0|unspecified
        JobPriority.Bulk=10|bulk
        JobPriority.Normal=50|normal
        JobPriority.High=70|high
        JobPriority.Critical=90|critical
        JobPriority.Realtime=100|realtime
        TenantRequirement.Unspecified=0|unspecified
        TenantRequirement.Optional=10|optional
        TenantRequirement.Required=20|required
        TenantRequirement.Forbidden=30|forbidden
        JobStatus.Unspecified=0|unspecified
        JobStatus.Ready=10|ready
        JobStatus.Blocked=15|blocked
        JobStatus.Suspended=20|suspended
        JobStatus.Paused=30|paused
        JobStatus.Idle=40|idle
        JobStatus.Executing=50|executing
        JobStatus.Succeeded=100|succeeded
        JobStatus.Failed=200|failed
        JobStatus.Cancelled=220|cancelled
        OutboxStatus.Unspecified=0|unspecified
        OutboxStatus.Pending=10|pending
        OutboxStatus.Claimed=20|claimed
        OutboxStatus.Quarantined=90|quarantined
        NamespaceStatus.Unspecified=0|unspecified
        NamespaceStatus.Active=10|active
        NamespaceStatus.Suspended=20|suspended
        MisfireStrategy.Unspecified=0|unspecified
        MisfireStrategy.Skip=10|skip
        MisfireStrategy.CatchUpOnce=20|catch-up-once
        MisfireStrategy.CatchUpLatest=30|catch-up-latest
        MisfireStrategy.CatchUpAll=40|catch-up-all
        ScheduleExpressionKind.Unspecified=0|unspecified
        ScheduleExpressionKind.Cron=10|cron
        ScheduleExpressionKind.Interval=20|interval
        ScheduleExpressionKind.Calendar=30|calendar
        ScheduleOrigin.Unspecified=0|unspecified
        ScheduleOrigin.Declared=10|declared
        ScheduleOrigin.Dynamic=20|dynamic
        ScheduleStatus.Unspecified=0|unspecified
        ScheduleStatus.Active=10|active
        ScheduleStatus.Paused=30|paused
        ScheduleStatus.Orphaned=240|orphaned
        ScheduledDelivery.Unspecified=0|unspecified
        ScheduledDelivery.Permanent=10|permanent
        ScheduledDelivery.PerOccurrence=20|per-occurrence
        ScheduleFullBehavior.Unspecified=0|unspecified
        ScheduleFullBehavior.Wait=10|wait
        ScheduleFullBehavior.Skip=20|skip
        ScheduleExpireAction.Unspecified=0|unspecified
        ScheduleExpireAction.Continue=10|continue
        ScheduleExpireAction.Pause=20|pause
        CalendarRole.Unspecified=0|unspecified
        CalendarRole.Occurrence=10|occurrence
        CalendarRole.Availability=20|availability
        CalendarStatus.Unspecified=0|unspecified
        CalendarStatus.Draft=10|draft
        CalendarStatus.Published=20|published
        CalendarStatus.Superseded=150|superseded
        CalendarStatus.Archived=240|archived
        OverdueDecision.Unspecified=0|unspecified
        OverdueDecision.Refuse=10|refuse
        OverdueDecision.Skip=20|skip
        ScheduleEvaluationStatus.Unspecified=0|unspecified
        ScheduleEvaluationStatus.Scheduled=10|scheduled
        ScheduleEvaluationStatus.WaitingForCapacity=20|waiting-for-capacity
        ScheduleEvaluationStatus.Exhausted=30|exhausted
        ScheduleEvaluationStatus.Failing=40|failing
        ScheduleEvaluationStatus.JobUnavailable=50|job-unavailable
        ScheduleEvaluationStatus.Resumed=60|resumed
        EntityKind.Unspecified=0|unspecified
        EntityKind.Alert=1|alert
        EntityKind.Calendar=2|calendar
        EntityKind.Definition=3|definition
        EntityKind.Job=4|job
        EntityKind.Namespace=5|namespace
        EntityKind.Tenant=6|tenant
        EntityKind.Worker=7|worker
        TenantStatus.Unspecified=0|unspecified
        TenantStatus.Active=10|active
        TenantStatus.Suspended=20|suspended
        WorkerStatus.Unspecified=0|unspecified
        WorkerStatus.Active=10|active
        WorkerStatus.Draining=80|draining
        WorkerStatus.Stopped=100|stopped
        WorkerStatus.Dead=200|dead
        LockKind.Unspecified=0|unspecified
        LockKind.Lock=10|lock
        LockKind.Concurrency=20|concurrency
        LockKind.Rate=30|rate
        LockKind.Turn=40|turn
        """;

    private const string ExpectedDescriptionHash = "25D8F604288B9B38BB8FA67389949EA0B5875A277C2A9BDEFB18FDF0B46820F7";

    [Fact]
    public void Frozen_contract_covers_every_family_and_value()
    {
        var expected = ExpectedContract
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseExpected)
            .ToDictionary(x => x.Key, StringComparer.Ordinal);
        var families = CodeFamilies();
        var actual = families.SelectMany(ReadFamily).ToDictionary(x => x.Key, StringComparer.Ordinal);

        Assert.Equal(33, families.Length);
        Assert.Equal(201, expected.Count);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());

        foreach (var (key, contract) in expected)
        {
            var value = actual[key];
            Assert.Equal(contract.Id, value.Id);
            Assert.Equal(contract.Code, value.Code);
            Assert.False(string.IsNullOrWhiteSpace(value.Description));
        }

        Assert.Equal(201, CodeManifests.All.Count);
        Assert.Equal(50, Enum.GetValues<EventCode>().Length);

        Assert.Equal((byte)200, (byte)JobStatus.Failed);
        Assert.Equal((byte)200, (byte)StepStatus.Failed);
        Assert.Equal((byte)200, (byte)CheckpointStatus.Failed);
        Assert.Equal((byte)200, (byte)AlertDeliveryStatus.Failed);
        Assert.Equal((byte)200, (byte)WorkerStatus.Dead);

        var payloads = new[] { JobPayloadFormat.None, JobPayloadFormat.Json, JobPayloadFormat.Bytes };
        Assert.Equal(204, actual.Count + payloads.Length);
        Assert.Equal([0, 1, 2], payloads.Select(p => (int)p.Id));

        var canonical = string.Join(
            "\n",
            actual
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}|{pair.Value.Id}|{pair.Value.Code}|{pair.Value.Description}")
        );
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        Assert.True(
            hash == ExpectedDescriptionHash,
            $"Frozen code contract changed (ids, codes, or descriptions). If deliberate, re-pin:\n"
                + $"    private const string ExpectedDescriptionHash = \"{hash}\";"
        );
    }

    [Fact]
    public void Every_family_round_trips_and_reads_an_unknown_id_as_its_id_zero_member()
    {
        foreach (var family in CodeFamilies())
        {
            Assert.Equal(typeof(byte), Enum.GetUnderlyingType(family));
            Assert.DoesNotContain(Enum.GetValues(family).Cast<object>(), value => Convert.ToByte(value) == byte.MaxValue);

            var extensionType = family.Assembly.GetType($"{family.Namespace}.{family.Name}Extensions")!;
            var fromId = extensionType.GetMethod("FromId", BindingFlags.Public | BindingFlags.Static)!;
            var fromCode = extensionType.GetMethod("FromCode", BindingFlags.Public | BindingFlags.Static)!;

            foreach (var entry in ReadFamily(family))
            {
                var enumValue = Enum.Parse(family, entry.MemberName);
                Assert.Equal(enumValue, fromId.Invoke(null, [entry.Id]));
                Assert.Equal(enumValue, fromCode.Invoke(null, [entry.Code]));

                var json = JsonSerializer.Serialize(enumValue, family);
                Assert.Equal(JsonSerializer.Serialize(entry.Code), json);
                Assert.Equal(enumValue, JsonSerializer.Deserialize(json, family));

                // The canonical string is the only accepted wire form: the numeric id is a storage
                // detail, so neither a JSON number nor the same digits quoted decode.
                Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize(entry.Id.ToString(), family));
                Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize($"\"{entry.Id}\"", family));
            }

            // Reading forward must not throw: an id this build does not know came from a newer Acta, so
            // it decodes to the id-0 member. FromCode stays strict, because it parses caller input where
            // an unrecognized code is a bad request, not a version gap.
            Assert.Equal(Enum.ToObject(family, 0), fromId.Invoke(null, [byte.MaxValue]));

            Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize("255", family));
            Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize("\"not-a-code\"", family));
        }
    }

    [Fact]
    public void Every_family_writes_an_undefined_value_as_its_id_zero_code()
    {
        // A value with no member can still reach Code or the JSON writer by a cast; the family names it
        // by its id-0 member instead of throwing.
        Assert.Equal("unspecified", ((EventCode)200).Code);
        Assert.Equal("unspecified", ((JobStatus)250).Code);
        Assert.Equal("unspecified", ((AlertProfile)250).Code);

        foreach (var family in CodeFamilies())
        {
            var zero = JsonSerializer.Serialize(Enum.ToObject(family, 0), family);
            Assert.Equal(zero, JsonSerializer.Serialize(Enum.ToObject(family, byte.MaxValue), family));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => EventCode.FromCode("event.from-a-newer-acta"));
    }

    [Fact]
    public void Every_family_keeps_id_zero_for_unspecified() =>
        Assert.All(CodeManifests.All.Where(entry => entry.Id == 0), entry => Assert.Equal("unspecified", entry.Code));

    [Fact]
    public void A_status_word_has_one_id_in_every_status_family()
    {
        var words = CodeManifests
            .All.Where(entry => entry.CodeKind.EndsWith("-status", StringComparison.Ordinal))
            .GroupBy(entry => entry.Code, entry => entry.Id);

        Assert.All(words, word => Assert.Single(word.Distinct()));
    }

    [Theory]
    [InlineData(typeof(EventCode))]
    [InlineData(typeof(EntityKind))]
    public void A_catalogue_family_is_one_run_from_one(Type family)
    {
        // Unspecified is 0 and the members follow without a gap, so a new one takes the highest id plus one.
        var ids = Enum.GetValuesAsUnderlyingType(family).Cast<byte>().Order().ToArray();

        Assert.Equal(Enumerable.Range(0, ids.Length).Select(id => (byte)id), ids);
    }

    [Fact]
    public void Payload_boundaries_are_enforced()
    {
        Assert.All(CodeFamilies(), family =>
            Assert.DoesNotContain(byte.MaxValue, Enum.GetValues(family).Cast<object>().Select(Convert.ToByte))
        );

        var custom128 = JobPayloadFormat.Custom(128, "consumer-128");
        var custom255 = JobPayloadFormat.Custom(255, "consumer-255");
        Assert.Equal((byte)128, custom128.Id);
        Assert.Equal(byte.MaxValue, custom255.Id);
    }

    [Fact]
    public void An_unknown_status_is_inert()
    {
        // An old worker reads a newer build's status as Unspecified; it must not treat it as finished.
        Assert.False(JobStatus.Unspecified.IsFinished);
    }

    [Fact]
    public void Lifecycle_classification_is_explicit_and_exhaustive()
    {
        Assert.False(JobStatus.Ready.IsFinished);
        Assert.False(JobStatus.Blocked.IsFinished);
        Assert.All([JobStatus.Succeeded, JobStatus.Failed, JobStatus.Cancelled], status => Assert.True(status.IsFinished));

        Assert.All([WorkerStatus.Unspecified, WorkerStatus.Active, WorkerStatus.Draining], status => Assert.False(status.IsFinished));
        Assert.All([WorkerStatus.Stopped, WorkerStatus.Dead], status => Assert.True(status.IsFinished));
    }

    private static Type[] CodeFamilies() =>
        [
            .. typeof(JobStatus)
                .Assembly.GetTypes()
                .Where(type => type.IsEnum && type.GetCustomAttribute<CodeKindAttribute>() is not null)
                .OrderBy(type => type.Name, StringComparer.Ordinal),
        ];

    private static IEnumerable<ActualCode> ReadFamily(Type family) =>
        family
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (Field: field, Code: field.GetCustomAttribute<CodeAttribute>()))
            .Where(item => item.Code is not null)
            .Select(item => new ActualCode(
                $"{family.Name}.{item.Field.Name}",
                item.Field.Name,
                Convert.ToByte(item.Field.GetValue(null)),
                item.Code!.Code,
                item.Code.Description
            ));

    private static ExpectedCode ParseExpected(string line)
    {
        var equals = line.IndexOf('=');
        var pipe = line.IndexOf('|', equals + 1);
        return new ExpectedCode(line[..equals], byte.Parse(line[(equals + 1)..pipe]), line[(pipe + 1)..]);
    }

    private sealed record ExpectedCode(string Key, byte Id, string Code);

    private sealed record ActualCode(string Key, string MemberName, byte Id, string Code, string Description);
}
