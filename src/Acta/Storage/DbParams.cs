using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Acta;

/// <summary>
/// Parameter spec helpers: build a <see cref="DbParameterSpec"/> from generated column /
/// value metadata, coerce its value to the driver-expected CLR type, and validate the spec
/// at bind time so under-specified metadata surfaces deterministically.
/// </summary>
internal static class DbParams
{
    public static DbParameterSpec For<T>(DbColumnSpec<T> spec, object? value) =>
        new(Name: spec.ParameterName, Value: value, Kind: spec.Kind, Size: spec.Size);

    public static DbParameterSpec For<T>(DbValueSpec<T> spec, T value) =>
        new(Name: spec.ParameterName, Value: value, Kind: spec.Kind, Size: spec.Size);

    public static object Coerce(DbParameterSpec p)
    {
        if (p.Value is null)
        {
            return DBNull.Value;
        }

        if (p.Kind == DbKind.UtcInstant && p.Value is DateTime dt)
        {
            return ToUtc(dt);
        }

        if (p.Kind == DbKind.Byte && p.Value is not byte)
        {
            return Convert.ToByte(p.Value, CultureInfo.InvariantCulture);
        }
        if (p.Kind == DbKind.Int16 && p.Value is not short)
        {
            return Convert.ToInt16(p.Value, CultureInfo.InvariantCulture);
        }
        if (p.Kind == DbKind.Int32 && p.Value is not int)
        {
            return Convert.ToInt32(p.Value, CultureInfo.InvariantCulture);
        }
        return p.Kind == DbKind.Int64 && p.Value is not long ? Convert.ToInt64(p.Value, CultureInfo.InvariantCulture) : p.Value;
    }

    /// <summary>
    /// Normalizes a caller-supplied instant to UTC for the bulk binders, which build provider rows
    /// directly and bypass <see cref="Coerce"/>: Local is converted, Unspecified is tagged UTC.
    /// </summary>
    public static DateTime ToUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    /// <summary>
    /// The array behind a payload's bytes when they occupy the entire backing array, and a copy otherwise.
    /// A <see cref="JobPayload"/> owns its array and nothing writes to it, so provider commands send it without copying.
    /// </summary>
    public static byte[] OwnedBytes(ReadOnlyMemory<byte> bytes) =>
        MemoryMarshal.TryGetArray(bytes, out var segment)
        && segment.Array is { } array
        && segment.Offset == 0
        && segment.Count == array.Length
            ? array
            : bytes.ToArray();

    /// <summary>
    /// A caller's expected version bound against a 32-bit version column: itself when the column can hold it, else -1,
    /// which no row's version is, so the verb answers as it does for any other stale version.
    /// </summary>
    public static int Int32Version(long expected) => expected is >= 0 and <= int.MaxValue ? (int)expected : -1;

    /// <summary>
    /// JSON array text (<c>[1,2]</c>) for SQL that expands an id set from it; null for an empty set, which binds as DBNull.
    /// </summary>
    public static string? JsonIdArray(IReadOnlyList<int>? values)
    {
        if (values is not { Count: > 0 })
        {
            return null;
        }

        var text = new StringBuilder("[");
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }
            text.Append(values[i].ToString(CultureInfo.InvariantCulture));
        }
        return text.Append(']').ToString();
    }

    /// <summary>JSON array text (<c>["a","b"]</c>) for the dialects whose SQL expands a name set from it.</summary>
    public static string JsonStringArray(IReadOnlyList<string> values)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var value in values)
            {
                json.WriteStringValue(value);
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The held executions as JSON array text (<c>[{"job_id":1,"execution_number":2}]</c>) for the dialects whose
    /// lease renewal expands them with OPENJSON or json_each.
    /// </summary>
    public static string JsonHeldExecutions(IReadOnlyList<(long JobId, long ExecutionNumber)> executions)
    {
        var text = new StringBuilder("[");
        for (var i = 0; i < executions.Count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }
            text.Append(
                CultureInfo.InvariantCulture,
                $"{{\"job_id\":{executions[i].JobId},\"execution_number\":{executions[i].ExecutionNumber}}}"
            );
        }
        return text.Append(']').ToString();
    }

    /// <summary>
    /// The held lock holds as JSON array text (<c>[{"lock_kind_code":10,"lock_key":"k","slot":0,"hold_token":"..."}]</c>),
    /// the token in the "D" format SQLite stores it in, for the dialects whose lease renewal expands them with OPENJSON or
    /// json_each.
    /// </summary>
    public static string JsonHeldLocks(IReadOnlyList<LockToken> locks)
    {
        var text = new StringBuilder("[");
        for (var i = 0; i < locks.Count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }
            text.Append(
                CultureInfo.InvariantCulture,
                $"{{\"lock_kind_code\":{(byte)locks[i].Kind},\"lock_key\":\"{JsonEncodedText.Encode(locks[i].Key)}\",\"slot\":{locks[i].Slot},\"hold_token\":\"{locks[i].HoldToken:D}\"}}"
            );
        }
        return text.Append(']').ToString();
    }

    /// <summary>
    /// A batch's completions for SQLite's batch completion: JSON array text, which the statement expands with jsonb_each,
    /// and every result's bytes laid end to end, so the text the statement reads over and over carries no result. A row
    /// names its result by where it starts, counted from one as substr counts, and by its length. A null field is left
    /// out, since every row is parsed and a missing key reads as null.
    /// </summary>
    public static (string Rows, byte[] Results) JsonCompletions(IReadOnlyList<CompleteExecutionsValues> completions)
    {
        var results = new byte[completions.Sum(c => c.Result.Length)];
        var at = 0;
        var text = new StringBuilder("[");
        for (var i = 0; i < completions.Count; i++)
        {
            var c = completions[i];
            c.Result.CopyTo(results.AsMemory(at));
            text.Append(i > 0 ? ",{" : "{");
            text.Append(CultureInfo.InvariantCulture, $"\"job_id\":{c.JobId},\"execution_number\":{c.ExecutionNumber}");
            text.Append(
                CultureInfo.InvariantCulture,
                $",\"succeeded\":{(c.Succeeded ? "true" : "false")},\"result_format_id\":{c.ResultFormatId}"
            );
            text.Append(CultureInfo.InvariantCulture, $",\"result_at\":{at + 1},\"result_length\":{c.Result.Length}");
            at += c.Result.Length;
            Field(text, "event_code", (byte)c.EventCode);
            Field(text, "reason", c.Reason);
            Field(text, "event_message", c.EventMessage);
            Field(text, "duration_ms", c.DurationMs);
            Field(text, "wait_ms", c.WaitMs);
            Field(text, "failure_count", c.FailureCount);
            Field(text, "retention_seconds", c.RetentionSeconds);
            Field(text, "reschedule_event_code", (byte?)c.RescheduleEventCode);
            Field(text, "reschedule_delay_seconds", c.RescheduleDelaySeconds);
            Field(text, "reschedule_resume_at_utc", UnixMs(c.RescheduleResumeAtUtc));
            Field(text, "wait_signal_name", c.WaitSignalName);
            Field(text, "handler_job_status_code", c.HandlerStatusCode);
            Field(text, "final_job_status_code", (byte?)c.FinalStatus);
            Field(text, "job_next_run_at_utc", UnixMs(c.JobNextRunAtUtc));
            text.Append('}');
        }
        return (text.Append(']').ToString(), results);
    }

    private static void Field(StringBuilder text, string name, long? value)
    {
        if (value is { } number)
        {
            text.Append(CultureInfo.InvariantCulture, $",\"{name}\":{number}");
        }
    }

    private static void Field(StringBuilder text, string name, string? value)
    {
        if (value is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $",\"{name}\":\"{JsonEncodedText.Encode(value)}\"");
        }
    }

    private static long? UnixMs(DateTime? value) =>
        value is { } instant ? new DateTimeOffset(ToUtc(instant)).ToUnixTimeMilliseconds() : null;

    public static void Validate(DbParameterSpec p)
    {
        if (string.IsNullOrWhiteSpace(p.Name))
        {
            throw new InvalidOperationException("SQL parameter name is required.");
        }

        if (p.Kind is DbKind.AsciiString or DbKind.UnicodeString && p.Size is null)
        {
            throw new InvalidOperationException(
                $"SQL parameter '{p.Name}' (DbKind.{p.Kind}) requires explicit Size: bind via DbParams.For(...) with generated metadata."
            );
        }
    }
}
