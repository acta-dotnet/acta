using System.Data.Common;
using System.Globalization;

namespace Acta;

/// <summary><see cref="AlertsOperations.RaiseAlertAsync"/>: one batch answering the post-raise occurrence.</summary>
internal sealed class RaiseAlertHandler(IDbSession session)
{
    public async Task<RaiseAlertResponse> HandleAsync(RaiseAlertCommand command, CancellationToken ct)
    {
        try
        {
            var rows = await session.ExecuteAsync(
                new StoreCommand("RaiseAlert"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, command.JobNamespace);
                    cmd.Add(session.Dialect, ActaSchema.Alert.JobId, command.JobId);
                    cmd.Add(session.Dialect, ActaSchema.Alert.AlertSeverityCode, (short)command.Severity);
                    cmd.Add(session.Dialect, ActaSchema.Alert.AlertKindCode, (short)command.Kind);
                    cmd.Add(session.Dialect, ActaSchema.Alert.Title, command.Title);
                    cmd.Add(session.Dialect, ActaSchema.Alert.AlertMessage, command.Message);
                    cmd.Add(session.Dialect, ActaSchema.Alert.ChannelName, command.ChannelName);
                    cmd.Add(session.Dialect, ActaSchema.Alert.DeliveryStatusCode, (short)command.DeliveryStatus);
                    cmd.Add(session.Dialect, ActaSchema.Alert.DeduplicationKey, command.DeduplicationKey);
                    cmd.Add(session.Dialect, ActaSchema.Sql.SourceExecutionNumber, command.SourceExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.Alert.AlertRef, command.AlertRef);
                },
                static reader =>
                    reader.IsDBNull(0)
                        ? null
                        : new RaiseAlertResponse(
                            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                            reader.IsDBNull(1) ? null : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                            reader.GetGuid(2)
                        ),
                ct
            );

            return rows.Count > 0 && rows[^1] is { } occurrence
                ? occurrence
                : throw new InvalidOperationException("raise_alert returned no occurrence_count.");
        }
        catch (DbException ex) when (ex.Message.Contains("ACTA:ALERT_UNKNOWN_JOB:", StringComparison.Ordinal))
        {
            throw new ArgumentException("The referenced job id does not exist.", "jobId", ex);
        }
    }
}
