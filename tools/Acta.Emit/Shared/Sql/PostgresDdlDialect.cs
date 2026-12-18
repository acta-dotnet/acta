using System.Globalization;
using System.Text;
using Acta.Emit.Shared.Model;

namespace Acta.Emit.Shared.Sql;

internal sealed class PostgresDdlDialect : SqlDdlDialect
{
    public override string ProviderToolName => "pg";

    // PostgreSQL asks for the CREATE right on the database before it looks whether the schema is there, so the installer
    // looks first and the migration never asks (PostgresSchemaMigrator.CreateSchemaAsync).
    public override string CreateSchemaStatement => $"-- The installer creates the schema {SchemaPlaceholder} when it is missing.";

    public override string? Terminator => null;

    public override string? TableGuardBegin(string tableName) => null;

    public override string? TableGuardEnd => null;

    public override string CreateTableClause => "CREATE TABLE IF NOT EXISTS";

    public override string CreateIndexClause(bool unique) => unique ? "CREATE UNIQUE INDEX IF NOT EXISTS" : "CREATE INDEX IF NOT EXISTS";

    public override string GuardColumnAdd(string tableName, string columnName, string columnDef) =>
        $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD COLUMN IF NOT EXISTS {columnDef};";

    public override string GuardCheckAdd(string tableName, string checkName, string checkSql) =>
        GuardConstraintAdd(
            tableName,
            checkName,
            $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD CONSTRAINT {checkName} CHECK ({checkSql});"
        );

    public override string GuardForeignKeyAdd(string tableName, DbForeignKeySpec fk, string targetTable, string onDelete) =>
        GuardConstraintAdd(
            tableName,
            fk.Name,
            $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD CONSTRAINT {fk.Name} FOREIGN KEY ({fk.Column}) REFERENCES {ForeignKeyTargetTable(targetTable)} ({fk.TargetColumn}){onDelete};"
        );

    private static string GuardConstraintAdd(string tableName, string constraintName, string statement) =>
        $"""
            DO $guard$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_constraint c
                    INNER JOIN pg_class t ON t.oid = c.conrelid
                    INNER JOIN pg_namespace n ON n.oid = t.relnamespace
                    WHERE n.nspname = '{SchemaPlaceholder}' AND t.relname = '{tableName}' AND c.conname = '{constraintName}'
                ) THEN
                    {statement}
                END IF;
            END
            $guard$;
            """;

    // Postgres requires the declared type before GENERATED ALWAYS AS; STORED is the only supported form.
    public override string RenderGeneratedColumn(ColumnModel c) => $"{c.Name} {RenderType(c)} GENERATED ALWAYS AS ({c.Generated}) STORED";

    public override string RenderType(ColumnModel c) =>
        c.Kind switch
        {
            DbKind.Boolean => "boolean",
            DbKind.Byte => "smallint",
            DbKind.Int16 => "smallint",
            DbKind.Int32 => "int4",
            DbKind.Int64 => "bigint",
            DbKind.Guid => "uuid",
            DbKind.UtcInstant => "timestamptz",
            DbKind.AsciiString => c.Size <= 0 ? "text" : $"varchar({c.Size})",
            DbKind.UnicodeString => c.Size <= 0 ? "text" : $"varchar({c.Size})",
            DbKind.BinaryPayload => "bytea",
            _ => throw new InvalidOperationException($"Unhandled DbKind {c.Kind} on {c.Property.DeclaringType?.Name}.{c.Property.Name}"),
        };

    public override string RenderDefault(DbDefault d, ColumnModel c) =>
        d switch
        {
            DbDefault.None => "",
            DbDefault.UtcNow => " DEFAULT now()",
            DbDefault.Zero => " DEFAULT 0",
            DbDefault.One => " DEFAULT 1",
            DbDefault.Ten => " DEFAULT 10",
            _ => throw new InvalidOperationException($"Unhandled DbDefault {d} on {c.Property.DeclaringType?.Name}.{c.Property.Name}"),
        };

    public override bool EmitSeedsAfterDdl => true;

    public override string? PostTableSeed(string tableName) =>
        tableName == "namespaces"
            ? "-- Seed: reserved system namespace (namespace_id=1, 'sys') for cross-namespace audit events. Collation-neutral.\n"
                + $"INSERT INTO {SchemaPlaceholder}.namespaces (namespace_id, namespace_name, namespace_status_code, description, created_at_utc, modified_at_utc)\n"
                + $"VALUES (1, 'sys', {(byte)NamespaceStatus.Active}, 'Reserved system namespace for cross-namespace audit events.', now(), now())\n"
                + "ON CONFLICT (namespace_id) DO NOTHING;"
            : null;

    public override string RenderIdentity(string tableName, ColumnModel c)
    {
        // namespaces reserves id 1 for the seeded 'sys' row; START WITH 2 avoids a post-seed setval
        // that would rewind an existing sequence on a script re-run.
        var options = new List<string>(2);
        if (tableName == "namespaces")
        {
            options.Add("START WITH 2");
        }

        if (c.IdentityCache > 0)
        {
            options.Add($"CACHE {c.IdentityCache.ToString(CultureInfo.InvariantCulture)}");
        }

        return options.Count == 0
            ? " GENERATED BY DEFAULT AS IDENTITY"
            : $" GENERATED BY DEFAULT AS IDENTITY ({string.Join(" ", options)})";
    }

    // Postgres has no table-level compression (TOAST handles large values), no sequential-key hint,
    // and no page locks, so the storage and locking opt-ins render nothing here.
    // No CACHE clause: PostgreSQL and CockroachDB then keep no block, and a block would hand numbers out of order across
    // sessions. nextval checks the caller's privilege on the sequence, so PUBLIC may draw from it, as it may from the job ids'.
    public override string? RenderSequence(string name) =>
        $"CREATE SEQUENCE IF NOT EXISTS {SchemaPlaceholder}.{name};\n" + $"GRANT USAGE ON SEQUENCE {SchemaPlaceholder}.{name} TO PUBLIC;";

    public override string TableTrailingOptions(EntityModel e) => "";

    public override string PrimaryKeyTrailingOptions(bool disablePageLocks) => "";

    public override void EmitProviderColumnChecks(StringBuilder sb, EntityModel e)
    {
        // Postgres has no tinyint; emit a range CHECK 0..255 for every Byte column, a code among them, so an id no
        // byte holds fails at the DB layer as SQL Server's tinyint fails it. Within the range a code column stores any
        // id, and a reader decodes one it does not know as the family's id-0 member (CONTRIBUTING.md, Schema migrations).
        foreach (var c in e.Columns.Where(c => c.Kind == DbKind.Byte))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"    , CONSTRAINT ck_{e.TableName}_{c.Name}_byte CHECK ({c.Name} BETWEEN 0 AND 255)"
            );
        }
    }

    public override string MigrationStamp(string stem) =>
        $"INSERT INTO {SchemaPlaceholder}.migrations (name, content_hash)\nVALUES ('{stem}', {SchemaMigration.ContentHashToken})\n"
        + "ON CONFLICT (name) DO NOTHING;";

    public override string WrapView(string qualifiedName, string select) => $"CREATE OR REPLACE VIEW {qualifiedName} AS\n{select};";
}
