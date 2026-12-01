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
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NamespaceName, command.JobNamespace));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.JobId, command.JobId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.AlertSeverityCode, (short)command.Severity));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.AlertKindCode, (short)command.Kind));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.Title, command.Title));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.AlertMessage, command.Message));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.ChannelName, command.ChannelName));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.DeliveryStatusCode, (short)command.DeliveryStatus));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.DeduplicationKey, command.DeduplicationKey));
                    cmd.Parameters.Add(
                        session.Dialect.CreateParameter(ActaSchema.Sql.SourceExecutionNumber, command.SourceExecutionNumber)
                    );
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.AlertRef, command.AlertRef));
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
