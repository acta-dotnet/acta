using System.Reflection;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The keys a scheduled root and an automatic alert are stored under are a protocol, so each is pinned byte for byte from
/// fixed inputs, against a hash computed outside the code: a change to one would admit an occurrence twice or open a
/// second incident beside the one already open.
/// </summary>
public sealed class StoredKeyProtocolTests
{
    private static readonly Guid Ref = Guid.Parse("7f3e2d1c-0b0a-4987-8654-3210fedcba98");

    [Fact]
    public void An_occurrence_key_hashes_its_job_and_schedule_names_and_carries_the_instant() =>
        Assert.Equal(
            "sys.occurrence.0d29692833ebd92d43603d80cfee3f2d.2026-11-26T02:00:00.0000000Z",
            ScheduleAdmitter.OccurrenceKey("billing.reconcile-ledger", "nightly", new DateTime(2026, 11, 26, 2, 0, 0, DateTimeKind.Utc))
        );

    [Fact]
    public void A_manual_key_is_its_firings_id_as_lowercase_hex() =>
        Assert.Equal("sys.manual.7f3e2d1c0b0a498786543210fedcba98", TriggerScheduleHandler.ManualKey(Ref));

    [Theory]
    [InlineData(
        AlertKindCode.FinalFailure,
        EventReason.UnhandledException,
        "auto:job_7f3e2d1c0b0a498786543210fedcba98:final-failure:unhandled-exception"
    )]
    [InlineData(AlertKindCode.FirstFailure, null, "auto:job_7f3e2d1c0b0a498786543210fedcba98:first-failure:none")]
    public void An_automatic_alert_key_is_the_jobs_ref_the_kind_and_the_reason(AlertKindCode kind, string? reason, string expected) =>
        Assert.Equal(expected, AlertsJob.AutomaticKey(Ref, kind, reason));

    [Fact]
    public void The_longest_automatic_alert_key_fits_the_key_column()
    {
        string?[] reasons =
        [
            .. typeof(EventReason)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsLiteral)
                .Select(field => (string?)field.GetRawConstantValue()),
            null,
        ];

        var longest = Enum.GetValues<AlertKindCode>()
            .SelectMany(kind => reasons.Select(reason => AlertsJob.AutomaticKey(Ref, kind, reason)))
            .MaxBy(key => key.Length)!;

        Assert.True(
            longest.Length <= ActaTextLimits.AlertDeduplicationKey,
            $"'{longest}' is {longest.Length} characters, past the {ActaTextLimits.AlertDeduplicationKey} the column holds."
        );
        Assert.Equal(longest, KeySyntax.Canonicalize(longest, "key", ActaTextLimits.AlertDeduplicationKey));
    }
}
