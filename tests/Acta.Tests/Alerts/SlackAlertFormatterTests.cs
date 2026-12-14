using System.Text.Json;
using Xunit;

namespace Acta.Tests.Alerts;

/// <summary>
/// Pure (no-network) coverage for <see cref="SlackAlertFormatter"/>: severity drives the emoji / color,
/// the header carries the title, and the optional fields (job, occurrences, runbook) are included only
/// when present. The payload round-trips through the source-generated JSON context.
/// </summary>
public sealed class SlackAlertFormatterTests
{
    private static readonly AlertRef TestAlertRef = new(new Guid("019826f0-0000-7000-8000-000000000001"));
    private static readonly JobRef TestJobRef = new(new Guid("019826f0-0000-7000-8000-00000000002a"));

    private static AlertNotification Notification(
        AlertSeverityCode severity = AlertSeverityCode.Error,
        bool withJob = true,
        int occurrenceCount = 1,
        string? runbookUrl = null
    ) =>
        new(
            AlertRef: TestAlertRef,
            JobNamespace: "orders",
            JobRef: withJob ? TestJobRef : null,
            Severity: severity,
            Kind: AlertKindCode.FinalFailure,
            Title: "Job 'charge' failed",
            Message: "Terminal failure: boom.",
            RunbookUrl: runbookUrl,
            OccurrenceCount: occurrenceCount,
            CreatedAtUtc: new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        );

    [Theory]
    [InlineData(AlertSeverityCode.Critical, "#b00020")]
    [InlineData(AlertSeverityCode.Error, "#d32f2f")]
    [InlineData(AlertSeverityCode.Warning, "#f9a825")]
    [InlineData(AlertSeverityCode.Info, "#2962ff")]
    public void Severity_drives_attachment_color(AlertSeverityCode severity, string expectedColor)
    {
        var msg = SlackAlertFormatter.Build(Notification(severity: severity));

        var attachment = Assert.Single(msg.Attachments);
        Assert.Equal(expectedColor, attachment.Color);
    }

    [Fact]
    public void Header_carries_title_and_message()
    {
        var msg = SlackAlertFormatter.Build(Notification());

        Assert.Contains("Job 'charge' failed", msg.Text);
        Assert.Contains("Terminal failure: boom.", msg.Text);
    }

    [Fact]
    public void Core_fields_always_present()
    {
        var msg = SlackAlertFormatter.Build(Notification());
        var fields = Assert.Single(msg.Attachments).Fields;

        Assert.Contains(fields, f => f.Title == "Alert" && f.Value == TestAlertRef.ToString());
        Assert.Contains(fields, f => f.Title == "Kind" && f.Value == nameof(AlertKindCode.FinalFailure));
        Assert.Contains(fields, f => f.Title == "Namespace" && f.Value == "orders");
        Assert.Contains(fields, f => f.Title == "Job" && f.Value == TestJobRef.ToString());
    }

    // The alert ref is the reader's only handle on the alert itself, so it is not conditional on the
    // alert having a subject job - a job-less alert used to arrive with nothing to address it by.
    [Fact]
    public void A_job_less_alert_still_carries_its_own_ref()
    {
        var fields = Assert.Single(SlackAlertFormatter.Build(Notification(withJob: false)).Attachments).Fields;

        Assert.Contains(fields, f => f.Title == "Alert" && f.Value == TestAlertRef.ToString());
        Assert.DoesNotContain(fields, f => f.Title == "Job");
    }

    [Fact]
    public void Optional_fields_appear_only_when_present()
    {
        var bare = SlackAlertFormatter.Build(Notification(withJob: false, occurrenceCount: 1));
        var bareFields = Assert.Single(bare.Attachments).Fields;
        Assert.DoesNotContain(bareFields, f => f.Title == "Job");
        Assert.DoesNotContain(bareFields, f => f.Title == "Occurrences");
        Assert.DoesNotContain(bareFields, f => f.Title == "Runbook");

        var rich = SlackAlertFormatter.Build(Notification(occurrenceCount: 5, runbookUrl: "https://rb"));
        var richFields = Assert.Single(rich.Attachments).Fields;
        Assert.Contains(richFields, f => f.Title == "Occurrences" && f.Value == "5");
        Assert.Contains(richFields, f => f.Title == "Runbook" && f.Value == "https://rb");
    }

    [Fact]
    public void Markup_characters_in_the_runbook_url_are_escaped()
    {
        var notification = Notification(runbookUrl: "https://example.test/rb?a=1&b=<!channel>");

        var fields = Assert.Single(SlackAlertFormatter.Build(notification).Attachments).Fields;

        Assert.Equal("https://example.test/rb?a=1&amp;b=&lt;!channel&gt;", Assert.Single(fields, f => f.Title == "Runbook").Value);
    }

    [Fact]
    public void Markup_characters_in_the_title_and_message_are_escaped()
    {
        // A failure's own text reaches both: unescaped, "<!channel>" pings a whole channel and "<url|text>" hides a link.
        var notification = Notification() with { Title = "Job <!channel> & co failed", Message = "See <https://example.test|the fix>" };

        var text = SlackAlertFormatter.Build(notification).Text;

        Assert.Contains("*Job &lt;!channel&gt; &amp; co failed*", text, StringComparison.Ordinal);
        Assert.EndsWith("See &lt;https://example.test|the fix&gt;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Payload_serializes_through_the_source_gen_context()
    {
        var msg = SlackAlertFormatter.Build(Notification(runbookUrl: "https://rb"));

        var json = JsonSerializer.Serialize(msg, AlertSlackJsonContext.Default.SlackMessage);

        Assert.Contains("\"text\":", json);
        Assert.Contains("\"attachments\":", json);
        Assert.Contains("\"color\":", json);
        Assert.Contains("\"fields\":", json);
        // WhenWritingNull is configured, but the model carries no nulls here; sanity-check it parses back.
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("attachments").ValueKind);
    }
}
