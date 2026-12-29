using System.Globalization;

namespace Acta;

internal static partial class CliOutput
{
    public static void WriteScheduleList(TextWriter writer, ListSchedulesResponse page, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteStartArray("items");
                foreach (var item in page.Items)
                {
                    w.WriteStartObject();
                    w.WriteString("jobNamespace", item.JobNamespace);
                    w.WriteString("jobName", item.JobName);
                    w.WriteString("scheduleName", item.ScheduleName);
                    w.WriteString("origin", item.Origin.Code);
                    w.WriteString("status", item.Status.Code);
                    w.WriteString("scheduledDelivery", item.ScheduledDelivery.Code);
                    w.WriteString("expressionKind", item.ExpressionKind.Code);
                    w.WriteString("expression", item.Expression);
                    w.WriteString("timeZoneId", item.TimeZoneId);
                    WriteJsonStringOrNull(w, "tenantName", item.TenantName);
                    w.WriteBoolean("hasInput", item.HasInput);
                    if (item.NextOccurrenceAtUtc is { } next)
                    {
                        w.WriteString("nextOccurrenceAtUtc", Instant(next));
                    }
                    else
                    {
                        w.WriteNull("nextOccurrenceAtUtc");
                    }
                    w.WriteNumber("version", item.Version);
                    WriteJsonStringOrNull(w, "jobRef", item.JobRef?.ToString());
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteBoolean("hasMore", page.HasMore);
                WriteJsonStringOrNull(w, "nextCursor", page.NextCursor);
            });
            return;
        }

        if (page.Items.Count == 0)
        {
            writer.WriteLine("(no schedules)");
            return;
        }

        foreach (var item in page.Items)
        {
            var next = item.NextOccurrenceAtUtc is { } n ? Instant(n) : "(none)";
            var tenant = item.TenantName is { } t ? $" tenant={t}" : "";
            var input = item.HasInput ? " input=yes" : "";
            var job = item.JobRef is { } jobRef ? $"  job={jobRef}" : "";
            writer.WriteLine(
                $"{item.JobNamespace}/{item.JobName}/{item.ScheduleName}  [{item.Origin.Code}] {item.Status.Code}  {item.ExpressionKind.Code}:{item.Expression} ({item.TimeZoneId}){tenant}{input}  next={next}{job}"
            );
        }

        if (page.HasMore && page.NextCursor is { } cursor)
        {
            writer.WriteLine($"next-cursor: {cursor}");
        }
    }

    public static void WriteScheduleDetail(TextWriter writer, GetScheduleResponse s, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobNamespace", s.JobNamespace);
                w.WriteString("jobName", s.JobName);
                w.WriteString("scheduleName", s.ScheduleName);
                w.WriteString("origin", s.Origin.Code);
                w.WriteString("status", s.Status.Code);
                w.WriteString("scheduledDelivery", s.ScheduledDelivery.Code);
                w.WriteString("expressionKind", s.ExpressionKind.Code);
                w.WriteString("expression", s.Expression);
                w.WriteString("timeZoneId", s.TimeZoneId);
                w.WriteString("misfireStrategy", s.MisfireStrategy.Code);
                w.WriteNumber("maxOutstanding", s.MaxOutstanding);
                w.WriteNumber("outstandingCount", s.OutstandingCount);
                w.WriteString("fullBehavior", s.FullBehavior.Code);
                WriteJsonStringOrNull(w, "availabilityCalendarName", s.AvailabilityCalendarName);
                WriteJsonStringOrNull(w, "tenantName", s.TenantName);
                WriteJsonStringOrNull(w, "inputFormat", s.InputFormat);
                WriteJsonStringOrNull(w, "inputText", s.InputText);
                if (s.NextOccurrenceAtUtc is { } next)
                {
                    w.WriteString("nextOccurrenceAtUtc", Instant(next));
                }
                else
                {
                    w.WriteNull("nextOccurrenceAtUtc");
                }
                if (s.StartAtUtc is { } start)
                {
                    w.WriteString("startAtUtc", Instant(start));
                }
                else
                {
                    w.WriteNull("startAtUtc");
                }
                if (s.EndBeforeUtc is { } end)
                {
                    w.WriteString("endBeforeUtc", Instant(end));
                }
                else
                {
                    w.WriteNull("endBeforeUtc");
                }
                w.WriteNumber("version", s.Version);
                WriteJsonStringOrNull(w, "jobRef", s.JobRef?.ToString());
            });
            return;
        }

        writer.WriteLine($"schedule: {s.JobNamespace}/{s.JobName}/{s.ScheduleName}");
        writer.WriteLine($"origin: {s.Origin.Code}");
        writer.WriteLine($"status: {s.Status.Code}");
        writer.WriteLine($"delivery: {s.ScheduledDelivery.Code}");
        writer.WriteLine($"expression: {s.ExpressionKind.Code} {s.Expression} ({s.TimeZoneId})");
        writer.WriteLine($"misfire: {s.MisfireStrategy.Code}");
        writer.WriteLine($"capacity: {s.OutstandingCount}/{s.MaxOutstanding} ({s.FullBehavior.Code})");
        writer.WriteLine($"tenant: {s.TenantName ?? "(none)"}");
        writer.WriteLine($"input-format: {s.InputFormat ?? "(none)"}");
        if (s.InputText is { } inputText)
        {
            writer.WriteLine($"input: {inputText}");
        }
        if (s.AvailabilityCalendarName is { } availability)
        {
            writer.WriteLine($"availability: {availability}");
        }
        if (s.StartAtUtc is { } startAt)
        {
            writer.WriteLine($"start-utc: {Instant(startAt)}");
        }
        if (s.EndBeforeUtc is { } endBefore)
        {
            writer.WriteLine($"end-utc: {Instant(endBefore)}");
        }
        writer.WriteLine($"next-utc: {(s.NextOccurrenceAtUtc is { } nextAt ? Instant(nextAt) : "(none)")}");
        writer.WriteLine($"version: {s.Version}");
        if (s.JobRef is { } jobRef)
        {
            writer.WriteLine($"job: {jobRef}");
        }
    }

    public static void WriteScheduleUpsert(TextWriter writer, ScheduleLookup target, UpsertScheduleResponse result, bool json)
    {
        var path = $"{target.JobNamespace}/{target.JobName}/{target.ScheduleName}";
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("schedule", path);
                w.WriteString("action", Code(result.Action));
                w.WriteBoolean("created", result.Created);
                WriteJsonStringOrNull(w, "status", result.Status?.Code);
                if (result.NextOccurrenceAtUtc is { } next)
                {
                    w.WriteString("nextOccurrenceAtUtc", Instant(next));
                }
                else
                {
                    w.WriteNull("nextOccurrenceAtUtc");
                }
                if (result.Version is { } version)
                {
                    w.WriteNumber("version", version);
                }
                else
                {
                    w.WriteNull("version");
                }
                if (result.Reason is { } reason)
                {
                    w.WriteString("reason", reason);
                }
            });
            return;
        }

        writer.WriteLine($"schedule: {path}");
        writer.WriteLine($"action: {Code(result.Action)}");
        writer.WriteLine($"created: {(result.Created ? "true" : "false")}");
        writer.WriteLine($"status: {(result.Status is { } s ? s.Code : "(none)")}");
        writer.WriteLine($"next-utc: {(result.NextOccurrenceAtUtc is { } n ? Instant(n) : "(none)")}");
        if (result.Version is { } v)
        {
            writer.WriteLine($"version: {v}");
        }
        if (result.Reason is { } r)
        {
            writer.WriteLine($"reason: {r}");
        }
    }

    public static void WriteScheduleRemove(TextWriter writer, ScheduleLookup target, RemoveScheduleResponse result, bool json)
    {
        var path = $"{target.JobNamespace}/{target.JobName}/{target.ScheduleName}";
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("schedule", path);
                w.WriteString("action", Code(result.Action));
                if (result.Version is { } version)
                {
                    w.WriteNumber("version", version);
                }
                else
                {
                    w.WriteNull("version");
                }
                if (result.Reason is { } reason)
                {
                    w.WriteString("reason", reason);
                }
            });
            return;
        }

        writer.WriteLine($"schedule: {path}");
        writer.WriteLine($"action: {Code(result.Action)}");
        if (result.Version is { } v)
        {
            writer.WriteLine($"version: {v}");
        }
        if (result.Reason is { } r)
        {
            writer.WriteLine($"reason: {r}");
        }
    }

    public static void WriteScheduleTrigger(TextWriter writer, ScheduleLookup target, TriggerScheduleResponse result, bool json)
    {
        var path = $"{target.JobNamespace}/{target.JobName}/{target.ScheduleName}";
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("schedule", path);
                w.WriteString("action", Code(result.Action));
                WriteJsonStringOrNull(w, "status", result.Status?.Code);
                WriteJsonStringOrNull(w, "jobRef", result.JobRef?.ToString());
            });
            return;
        }

        writer.WriteLine($"schedule: {path}");
        writer.WriteLine($"action: {Code(result.Action)}");
        writer.WriteLine($"status: {(result.Status is { } s ? s.Code : "(none)")}");
        if (result.JobRef is { } jobRef)
        {
            writer.WriteLine($"job: {jobRef}");
        }
    }

    /// <summary>Writes each coming firing in the schedule's own zone, with the offset in force then, and in UTC.</summary>
    public static void WriteSchedulePreview(
        TextWriter writer,
        ScheduleLookup target,
        PreviewScheduleResponse preview,
        DateTimeOffset? fromUtc,
        bool json
    )
    {
        var path = $"{target.JobNamespace}/{target.JobName}/{target.ScheduleName}";
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("schedule", path);
                w.WriteString("expression", preview.Expression);
                w.WriteString("timeZoneId", preview.TimeZoneId);
                w.WriteStartArray("nextOccurrencesUtc");
                foreach (var occurrence in preview.NextOccurrencesUtc)
                {
                    w.WriteStringValue(Instant(occurrence));
                }
                w.WriteEndArray();
            });
            return;
        }

        writer.WriteLine($"schedule: {path}");
        writer.WriteLine($"expression: {preview.Expression} ({preview.TimeZoneId})");
        if (preview.NextOccurrencesUtc.Count == 0)
        {
            writer.WriteLine(fromUtc is { } from ? $"(no firing after {Instant(from.UtcDateTime)})" : "(no coming firing)");
            return;
        }

        var zone = NextOccurrenceCalculator.ResolveTimeZone(preview.TimeZoneId);
        foreach (var occurrence in preview.NextOccurrencesUtc)
        {
            var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(occurrence, TimeSpan.Zero), zone);
            writer.WriteLine($"{local.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture)}  {Instant(occurrence)}");
        }
    }
}
