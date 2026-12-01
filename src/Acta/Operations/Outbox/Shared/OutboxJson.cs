using System.Text;

namespace Acta;

/// <summary>
/// The JSON arguments the set-based outbox finalizes bind: an id array, or the per-row records
/// <see cref="OutboxSchema.Sql.RowRecords"/> describes.
/// </summary>
internal static class OutboxJson
{
    /// <summary>The physical width of <c>failure_message</c> on every provider, so a long error never overflows the write.</summary>
    private const int MaxLastError = 512;

    /// <summary>
    /// The claimed ids as a JSON array of canonical GUID text. GUIDs contain no JSON-significant characters,
    /// so no escaping is required.
    /// </summary>
    public static string IdArray(IReadOnlyList<Guid> ids)
    {
        var builder = new StringBuilder(ids.Count * 40 + 2).Append('[');
        for (var index = 0; index < ids.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append('"').Append(ids[index].ToString()).Append('"');
        }

        return builder.Append(']').ToString();
    }

    /// <summary>NULL, not an empty array, is the every-quarantined-row form the operator SQL tests for.</summary>
    public static string? OptionalIdArray(IReadOnlyList<Guid>? ids) => ids is null ? null : IdArray(ids);

    /// <summary>The per-row reschedule records.</summary>
    public static string Reschedules(IReadOnlyList<OutboxReschedule> rows) => JsonRows.Array(rows, static (writer, row, _) =>
        {
            writer.WriteString("job_ref", row.JobRef.ToString());
            writer.WriteNumber("failure_count", row.FailureCount);
            writer.WriteNumber("backoff_seconds", row.BackoffSeconds);
            JsonRows.Text(writer, "failure_message", LastError(row.LastError));
        });

    /// <summary>The per-row quarantine records.</summary>
    public static string Quarantines(IReadOnlyList<OutboxQuarantine> rows) => JsonRows.Array(rows, static (writer, row, _) =>
        {
            writer.WriteString("job_ref", row.JobRef.ToString());
            writer.WriteNumber("failure_count", row.FailureCount);
            JsonRows.Text(writer, "failure_message", LastError(row.LastError));
        });

    /// <summary>
    /// Cut through <see cref="MessageTruncator"/>, not raw: failure_message carries handler exception text, and a
    /// raw cut can split a surrogate pair, which Npgsql's UTF-8 encoder rejects - failing the very write that
    /// records why the row failed.
    /// </summary>
    private static string? LastError(string? value) => MessageTruncator.Truncate(value, MaxLastError);
}
