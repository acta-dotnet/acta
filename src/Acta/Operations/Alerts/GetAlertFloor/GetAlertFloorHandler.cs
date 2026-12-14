namespace Acta;

/// <summary>
/// <see cref="AlertsOperations.GetAlertFloorAsync"/>: reads the namespace's <c>sys.alerts</c> cursor and skip records in
/// one query and decodes them with Acta's own JSON, which a sys. job writes.
/// </summary>
internal sealed class GetAlertFloorHandler(IDbSession session)
{
    public async Task<GetAlertFloorResponse> HandleAsync(GetAlertFloorQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "GetAlertFloor",
            cmd => cmd.Add(session.Dialect, ActaSchema.Definition.NamespaceId, query.NamespaceId),
            DbProjectionResolver.Resolve<GetAlertFloorRow>(),
            ct
        );

        var cursor = new AlertsCursor(DateTime.MinValue, 0L, 0L);
        List<PoisonAlertEvent> poison = [];
        foreach (var row in rows)
        {
            if (row.CheckpointName is not { } name || row.Value is null)
            {
                continue;
            }

            var payload = JobPayload.Trusted(JobPayloadFormat.Json, row.Value);
            if (name == AlertsCursor.VariableName)
            {
                cursor = JsonJobPayloadSerializer.Default.Deserialize<AlertsCursor>(payload);
            }
            else if (PoisonAlertEvent.Parse(name, JsonJobPayloadSerializer.Default.Deserialize<string>(payload)) is { } skip)
            {
                poison.Add(skip);
            }
        }

        return new GetAlertFloorResponse(rows.Count > 0, cursor, poison);
    }
}

/// <summary>
/// One projection variable of a namespace's <c>sys.alerts</c> slot: the cursor or a skip record. A null name is the
/// slot itself with no such variable; no row at all means the namespace has no slot.
/// </summary>
[DbProjection]
internal sealed class GetAlertFloorRow
{
    public readonly string? CheckpointName;
    public readonly byte[]? Value;

    public GetAlertFloorRow(string? CheckpointName, byte[]? Value)
    {
        this.CheckpointName = CheckpointName;
        this.Value = Value;
    }
}
