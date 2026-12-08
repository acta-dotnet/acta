using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Schema;

/// <summary>
/// Tables marked <c>DisablePageLocks</c> take row locks only: every new row lands on their last pages, and a locking
/// read that scanned them with page locks queued behind every writer there. Losing the option shows elsewhere only as an
/// occasional convoy.
/// </summary>
public sealed class MsSqlRowLocksSpec : IntegrationSpec<ConformanceFixture>
{
    [Fact(DisplayName = "Every index of every DisablePageLocks table refuses page locks")]
    public async Task Disable_page_locks_tables_refuse_page_locks()
    {
        var ct = TestContext.Current.CancellationToken;
        var tables = ActaEntitySchema.Entities.Where(static e => e.DisablePageLocks).Select(static e => e.TableName).ToArray();
        Assert.NotEmpty(tables);
        var objectIds = string.Join(", ", tables.Select(t => $"OBJECT_ID(N'{Schema.SchemaName}.{t}')"));

        var (indexes, pageLocking) = await TestDdl.RunAsync(async () =>
        {
            await using var connection = new SqlConnection(Schema.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT COUNT(*), COALESCE(SUM(CASE WHEN allow_page_locks = 1 THEN 1 ELSE 0 END), 0)
                FROM sys.indexes
                WHERE object_id IN ({objectIds})
                    AND index_id > 0;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return (reader.GetInt32(0), reader.GetInt32(1));
        });

        Assert.True(indexes > 0, $"DisablePageLocks tables ({string.Join(", ", tables)}) have no indexes in the shared schema.");
        Assert.Equal(0, pageLocking);
    }
}
