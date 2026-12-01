namespace Acta;

/// <summary>
/// <see cref="AlertsOperations.UpdateAlertDeliveryAsync"/>: one statement; a returned row means this attempt
/// still owned the version it observed.
/// </summary>
internal sealed class UpdateAlertDeliveryHandler(IDbSession session)
{
    public async Task<UpdateAlertDeliveryResponse> HandleAsync(UpdateAlertDeliveryCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("UpdateAlertDelivery"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.AlertId, command.AlertId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.Version, command.ExpectedVersion));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.DeliveryStatusCode, (short)command.Status));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.RetryCount, command.RetryCount));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.RetryAfterUtc, command.RetryAfterUtc));
            },
            static _ => true,
            ct
        );
        return new UpdateAlertDeliveryResponse(rows.Count != 0);
    }
}
