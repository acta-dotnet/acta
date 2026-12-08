using System.Data.Common;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Test-only schema drop for explicit dev resets (<c>DatabaseSetup</c>) and throwaway preflight probe cleanup.
/// Shipped assemblies never carry <c>DROP SCHEMA</c> or dynamic <c>sp_executesql</c> teardown SQL.
/// </summary>
internal static class TestSchemaDropper
{
    private const int DefaultCommandTimeoutSeconds = 30;

    // SQL Server has no `DROP SCHEMA ... CASCADE`: drop installed routines, FKs, views, tables, sequences,
    // and user-defined types in dependency order before dropping the schema container.
    private const string SqlServerScript = """
        DECLARE @sql NVARCHAR(MAX) = N'';

        SELECT @sql += N'DROP PROCEDURE {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10)
        FROM sys.procedures
        WHERE SCHEMA_NAME(schema_id) = N'{{schema}}';
        SELECT @sql += N'DROP FUNCTION {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10)
        FROM sys.objects
        WHERE type IN ('FN', 'IF', 'TF') AND SCHEMA_NAME(schema_id) = N'{{schema}}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;

        SET @sql = N'';
        SELECT @sql += N'ALTER TABLE {{schema}}.' + QUOTENAME(t.name) + N' DROP CONSTRAINT ' + QUOTENAME(fk.name) + N';' + CHAR(10)
        FROM sys.foreign_keys fk
        JOIN sys.tables t ON t.object_id = fk.parent_object_id
        WHERE SCHEMA_NAME(t.schema_id) = N'{{schema}}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;

        SET @sql = N'';
        SELECT @sql += N'DROP VIEW {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10) FROM sys.views
        WHERE SCHEMA_NAME(schema_id) = N'{{schema}}';
        SELECT @sql += N'DROP TABLE {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10) FROM sys.tables
        WHERE SCHEMA_NAME(schema_id) = N'{{schema}}';
        SELECT @sql += N'DROP SEQUENCE {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10)
        FROM sys.sequences
        WHERE SCHEMA_NAME(schema_id) = N'{{schema}}';
        SELECT @sql += N'DROP TYPE {{schema}}.' + QUOTENAME(name) + N';' + CHAR(10)
        FROM sys.types
        WHERE is_user_defined = 1 AND SCHEMA_NAME(schema_id) = N'{{schema}}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;

        IF SCHEMA_ID(N'{{schema}}') IS NOT NULL EXEC (N'DROP SCHEMA {{schema}}');
        """;

    private const string PostgresScript = "DROP SCHEMA IF EXISTS {{schema}} CASCADE;";

    public static async Task DropSchemaAsync(
        DbConnection connection,
        string dialectToken,
        string schemaName,
        CancellationToken ct,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));

        var template = dialectToken switch
        {
            "pg" => PostgresScript,
            "mssql" => SqlServerScript,
            _ => throw new ArgumentOutOfRangeException(nameof(dialectToken), dialectToken, "TestSchemaDropper supports 'pg' and 'mssql'."),
        };

        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = SchemaQualifier.Render(template, dialectToken, schemaName);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
