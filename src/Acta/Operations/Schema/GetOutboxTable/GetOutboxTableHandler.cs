using System.Data.Common;
using System.Globalization;

namespace Acta;

/// <summary><see cref="SchemaOperations.GetOutboxTableAsync"/>: one probe of the catalog's outbox table.</summary>
internal sealed class GetOutboxTableHandler(DbConnection connection, SqlResourceCatalog sql, int commandTimeoutSeconds)
{
    public async Task<GetOutboxTableResponse> HandleAsync(GetOutboxTableQuery query, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = query.Transaction;
        cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = sql.Load("GetOutboxTable");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new GetOutboxTableResponse(Exists: false, IsComplete: false);
        }

        return new GetOutboxTableResponse(
            Exists: Convert.ToBoolean(reader.GetValue(0), CultureInfo.InvariantCulture),
            IsComplete: Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture)
        );
    }
}
