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
                cmd.Add(session.Dialect, ActaSchema.Alert.AlertId, command.AlertId);
                cmd.Add(session.Dialect, ActaSchema.Alert.Version, command.ExpectedVersion);
                cmd.Add(session.Dialect, ActaSchema.Alert.DeliveryStatusCode, (short)command.Status);
                cmd.Add(session.Dialect, ActaSchema.Alert.RetryCount, command.RetryCount);
                cmd.Add(session.Dialect, ActaSchema.Alert.RetryAfterUtc, command.RetryAfterUtc);
            },
            static _ => true,
            ct
        );
        return new UpdateAlertDeliveryResponse(rows.Count != 0);
    }
}
