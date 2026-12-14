using System.Globalization;
using System.Text;
using Acta.Emit.Shared.Model;

namespace Acta.Emit.Shared.Sql;

/// <summary>
/// SQLite DDL strategy. SQLite is embedded and single-node: no schema container, no stored routines,
/// no sequences, and dynamic typing. Integer surrogate keys are rendered
/// as the rowid alias with <c>AUTOINCREMENT</c>; instants are INTEGER epoch-milliseconds so they
/// compare chronologically; payloads are BLOB. Provider feature resources own executable inline SQL.
/// </summary>
internal sealed class SqliteDdlDialect : SqlDdlDialect
{
    public override string ProviderToolName => "sqlite";

    public override bool InlineIntegerPrimaryKey => true;

    // SQLite has no CREATE SCHEMA; the schema is the prefix of every name in main. The emitted statement is
    // a comment so the migration script stays structurally uniform across providers.
    public override string CreateSchemaStatement => $"-- SQLite has no schemas; every name in main takes the prefix {SchemaPlaceholder}_.";

    public override string? Terminator => null;

    public override string? TableGuardBegin(string tableName) => null;

    public override string? TableGuardEnd => null;

    public override string CreateTableClause => "CREATE TABLE IF NOT EXISTS";

    public override string CreateIndexClause(bool unique) => unique ? "CREATE UNIQUE INDEX IF NOT EXISTS" : "CREATE INDEX IF NOT EXISTS";

    public override bool SupportsIncludedColumns => false;

    // SQLite qualifies the index name and forbids a qualifier on its table, which takes the prefix alone.
    public override string IndexNameAndTable(string indexName, string tableName) =>
        $"{SchemaPlaceholder}.{indexName} ON {SchemaPlaceholder}_{tableName}";

    // SQLite forbids a qualifier in a REFERENCES clause; the target takes the prefix alone.
    public override string ForeignKeyTargetTable(string tableName) => $"{SchemaPlaceholder}_{tableName}";

    // STRICT tables require a datatype on every column, generated ones included. VIRTUAL, because ALTER TABLE ADD COLUMN
    // refuses a STORED one, so a later release can still add an override.
    public override string RenderGeneratedColumn(ColumnModel c) => $"{c.Name} {RenderType(c)} AS ({c.Generated}) VIRTUAL";

    public override string RenderType(ColumnModel c) =>
        c.Kind switch
        {
            DbKind.Boolean => "integer",
            DbKind.Byte => "integer",
            DbKind.Int16 => "integer",
            DbKind.Int32 => "integer",
            DbKind.Int64 => "integer",
            DbKind.Guid => "text",
            DbKind.UtcInstant => "integer",
            DbKind.AsciiString => "text",
            DbKind.UnicodeString => "text",
            DbKind.BinaryPayload => "blob",
            _ => throw new InvalidOperationException($"Unhandled DbKind {c.Kind} on {c.Property.DeclaringType?.Name}.{c.Property.Name}"),
        };

    public override string RenderDefault(DbDefault d, ColumnModel c) =>
        d switch
        {
            DbDefault.None => "",
            DbDefault.UtcNow => $" DEFAULT ({NowExpression})",
            DbDefault.Zero => " DEFAULT 0",
            DbDefault.One => " DEFAULT 1",
            DbDefault.Ten => " DEFAULT 10",
            _ => throw new InvalidOperationException(
                $"Unhandled DbDefault {d} on {c.Property.DeclaringType?.Name}.{c.Property.Name} for SQLite"
            ),
        };

    public override string? PostTableSeed(string tableName) =>
        tableName == "namespaces"
            ? "-- Seed: reserved system namespace (namespace_id=1, 'sys') for cross-namespace audit events. Collation-neutral.\n"
                + $"INSERT OR IGNORE INTO {SchemaPlaceholder}.namespaces (namespace_id, namespace_name, namespace_status_code, description, created_at_utc, modified_at_utc)\n"
                + $"VALUES (1, 'sys', {(byte)NamespaceStatusCode.Active}, 'Reserved system namespace for cross-namespace audit events.', {NowExpression}, {NowExpression});"
            : null;

    // Never reached: every identity column is folded inline as the AUTOINCREMENT rowid alias
    // (InlineIntegerPrimaryKey).
    public override string RenderIdentity(string tableName, ColumnModel c) =>
        throw new InvalidOperationException("SQLite renders surrogate keys inline as the AUTOINCREMENT rowid alias.");

    // STRICT enforces column type affinity (catches a wrong-typed insert at the DB layer). Narrow composite-PK
    // tables with no blobs or rowid references use WITHOUT ROWID to store rows in one clustered PK B-tree.
    public override string TableTrailingOptions(EntityModel e) =>
        e.TableName is "tags" or "locks" or "deployments" ? " WITHOUT ROWID, STRICT" : " STRICT";

    public override string PrimaryKeyTrailingOptions(bool disablePageLocks) => "";

    public override void EmitProviderColumnChecks(StringBuilder sb, EntityModel e)
    {
        // SQLite stores all integers as 64-bit; emit the 0..255 range CHECK for plain Byte columns so
        // out-of-range ids fail at the DB layer (parity with the Postgres smallint range check). A code
        // column carries no CHECK, as on Postgres.
        foreach (var c in e.Columns.Where(c => c.Kind == DbKind.Byte && !c.IsCoded))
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

    // The epoch-milliseconds instant every SQLite column and token encodes.
    public override string NowExpression => "CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)";

    public override string WrapView(string qualifiedName, string select) =>
        $"DROP VIEW IF EXISTS {qualifiedName};\nCREATE VIEW {qualifiedName} AS\n{select};";
}
