using System.Text;
using Acta.Emit.Shared.Model;

namespace Acta.Emit.Shared.Sql;

/// <summary>
/// Provider DDL strategy. <see cref="SqlSchemaEmitter"/> walks the model once and delegates every
/// provider-specific syntactic choice to a concrete dialect.
/// </summary>
internal abstract class SqlDdlDialect
{
    public const string SchemaPlaceholder = SchemaQualifier.Token;

    public abstract string ProviderToolName { get; }

    /// <summary>
    /// The batch every migration opens with, or null. SQL Server's sets the session options a filtered index needs when it
    /// is created, so the runner and a DBA's client apply the migration under the same options.
    /// </summary>
    public virtual string? SessionOptions => null;

    /// <summary>
    /// Whether the identity column is rendered inline as the table's whole key
    /// (<c>INTEGER PRIMARY KEY AUTOINCREMENT</c>, the SQLite rowid alias that auto-assigns ids
    /// without reuse) instead of an identity/sequence default under the declared table-level
    /// constraint. SQLite returns <c>true</c>.
    /// </summary>
    public virtual bool InlineIntegerPrimaryKey => false;

    /// <summary>Primary-key columns emitted by this dialect for <paramref name="pk"/>.</summary>
    public virtual IReadOnlyList<string> PrimaryKeyColumns(DbPrimaryKeySpec pk) => pk.Columns;

    /// <summary>Effective primary-key columns on this dialect, accounting for inline rowid identity keys.</summary>
    public IReadOnlyList<string> EffectivePrimaryKeyColumns(EntityModel e) =>
        InlineIntegerPrimaryKey && e.Columns.FirstOrDefault(c => c.IsIdentity) is { } id ? [id.Name] : PrimaryKeyColumns(e.PrimaryKey);

    /// <summary>Whether this dialect emits <paramref name="idx"/> on <paramref name="e"/>.</summary>
    public bool IncludesIndex(EntityModel e, DbIndexSpec idx) =>
        idx.Dialects?.Contains(ProviderToolName) != false
        && (!idx.OmitWhenPrimaryKeyLeads || !DbPrimaryKeySpec.LeadsWith(EffectivePrimaryKeyColumns(e), idx.Columns));

    public abstract string CreateSchemaStatement { get; }

    public abstract string? Terminator { get; }

    /// <summary>
    /// What the <c>{{now}}</c> token renders to, or null where the token is refused: only SQLite encodes
    /// the instant itself; the servers use their native now().
    /// </summary>
    public virtual string? NowExpression => null;

    /// <summary>
    /// Opening idempotency guard around one table's CREATE TABLE + indexes (SQL Server
    /// <c>IF OBJECT_ID(...) IS NULL BEGIN</c>); null when the dialect guards per statement instead.
    /// </summary>
    public abstract string? TableGuardBegin(string tableName);

    /// <summary>Closing counterpart of <see cref="TableGuardBegin"/>; null when unused.</summary>
    public abstract string? TableGuardEnd { get; }

    /// <summary>The CREATE TABLE keywords, including <c>IF NOT EXISTS</c> where the dialect supports it.</summary>
    public abstract string CreateTableClause { get; }

    /// <summary>The CREATE INDEX keywords, including <c>IF NOT EXISTS</c> where the dialect supports it.</summary>
    public abstract string CreateIndexClause(bool unique);

    /// <summary>Whether CREATE INDEX takes an <c>INCLUDE</c> list; SQLite has none and indexes the key columns alone.</summary>
    public virtual bool SupportsIncludedColumns => true;

    /// <summary>
    /// The <c>index-name ON table</c> fragment of a CREATE INDEX. SQL Server / PostgreSQL qualify the
    /// table (<c>idx ON schema.table</c>); SQLite qualifies the index name instead and gives the
    /// table its prefixed name alone (<c>schema.idx ON schema_table</c>), per its grammar.
    /// </summary>
    public virtual string IndexNameAndTable(string indexName, string tableName) => $"{indexName} ON {SchemaPlaceholder}.{tableName}";

    /// <summary>
    /// The foreign-key target table reference. SQL Server / PostgreSQL qualify it with the schema;
    /// SQLite forbids a qualifier in a <c>REFERENCES</c> clause, so it returns the prefixed name alone.
    /// </summary>
    public virtual string ForeignKeyTargetTable(string tableName) => $"{SchemaPlaceholder}.{tableName}";

    public abstract string RenderType(ColumnModel c);

    /// <summary>
    /// Renders a store-generated (computed) column definition line from <see cref="ColumnModel.Generated"/>.
    /// Always read-only; no NULL/NOT NULL or DEFAULT applies (nullability follows
    /// the expression). SQL Server infers the type (<c>AS (expr) PERSISTED</c>); Postgres requires it
    /// (<c>type GENERATED ALWAYS AS (expr) STORED</c>); SQLite is <c>AS (expr) VIRTUAL</c>, computed on read.
    /// </summary>
    public abstract string RenderGeneratedColumn(ColumnModel c);

    public abstract string RenderDefault(DbDefault d, ColumnModel c);

    /// <summary>The allocation clause of an identity column, with its <see cref="ColumnModel.IdentityCache"/> where the dialect has one.</summary>
    public abstract string RenderIdentity(string tableName, ColumnModel c);

    /// <summary>
    /// The statement creating the sequence of an identity drawn in ranges, emitted before its table since the column's
    /// default names it; null where the dialect keeps one ascending identity.
    /// </summary>
    public virtual string? RenderRangeSequence(string tableName, ColumnModel c) => null;

    /// <summary>
    /// The statement creating a table's own sequence (<see cref="EntityModel.Sequence"/>), one that hands its numbers out
    /// in the order they are asked for; null where the dialect has no sequences.
    /// </summary>
    public virtual string? RenderSequence(string name) => null;

    /// <summary>
    /// Trailing <c>WITH (...)</c> clause for the table's <c>CREATE TABLE</c>, driven by the entity's
    /// storage flags (e.g. <see cref="DbTableAttribute.PageCompression"/>). Empty when none apply.
    /// </summary>
    public abstract string TableTrailingOptions(EntityModel e);

    /// <summary>
    /// The statement setting a table's lock escalation to match <see cref="DbTableAttribute.DisableLockEscalation"/>, run
    /// after its <c>CREATE TABLE</c> or when the flag changes; null on providers that do not escalate.
    /// </summary>
    public virtual string? TableLockEscalation(string tableName, bool disabled) => null;

    /// <summary>
    /// The statement setting every index of a table to match <see cref="DbTableAttribute.DisablePageLocks"/> when the flag
    /// changes; a new table takes it from its index options. Null on providers without page locks.
    /// </summary>
    public virtual string? TablePageLocks(string tableName, bool disabled) => null;

    /// <summary>
    /// A delta's <c>CREATE INDEX</c> with its own existence guard, so the published script re-runs over an upgraded
    /// schema. Unchanged where <see cref="CreateIndexClause"/> already says <c>IF NOT EXISTS</c>.
    /// </summary>
    public virtual string GuardIndexCreate(string tableName, string indexName, string createIndex) => createIndex;

    /// <summary>
    /// A delta's <c>ALTER TABLE ... ADD</c> column statement with a provider existence guard where the dialect supports
    /// one, so a published provisioning script re-runs cleanly over an upgraded schema.
    /// </summary>
    public virtual string GuardColumnAdd(string tableName, string columnName, string columnDef) =>
        $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD {columnDef};";

    /// <summary>
    /// A delta's <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK</c> statement with a provider existence guard where the
    /// dialect supports one.
    /// </summary>
    public virtual string GuardCheckAdd(string tableName, string checkName, string checkSql) =>
        $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD CONSTRAINT {checkName} CHECK ({checkSql});";

    /// <summary>
    /// A delta's <c>ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY</c> statement with a provider existence guard where
    /// the dialect supports one.
    /// </summary>
    public virtual string GuardForeignKeyAdd(string tableName, DbForeignKeySpec fk, string targetTable, string onDelete) =>
        $"ALTER TABLE {SchemaPlaceholder}.{tableName} ADD CONSTRAINT {fk.Name} FOREIGN KEY ({fk.Column}) REFERENCES {ForeignKeyTargetTable(targetTable)} ({fk.TargetColumn}){onDelete};";

    /// <summary>
    /// Trailing <c>WITH (...)</c> clause for the inline primary-key constraint, from the dialect's own key options and the
    /// table's <see cref="DbTableAttribute.DisablePageLocks"/>. Empty when none apply.
    /// </summary>
    public abstract string PrimaryKeyTrailingOptions(bool disablePageLocks);

    /// <summary>
    /// Trailing <c>WITH (...)</c> clause for a <c>CREATE INDEX</c>, driven by the index's storage flags and the table's
    /// compression and <see cref="DbTableAttribute.DisablePageLocks"/> flags. Empty when none apply.
    /// </summary>
    public virtual string IndexTrailingOptions(EntityModel e, DbIndexSpec idx) => "";

    /// <summary>
    /// Per-table CHECK constraints the dialect requires beyond the shared set (e.g. the Postgres byte
    /// range, which SQL Server enforces natively via tinyint).
    /// </summary>
    public abstract void EmitProviderColumnChecks(StringBuilder sb, EntityModel e);

    /// <summary>
    /// Idempotent INSERT recording this migration in <c>migrations</c> under its file stem (the table
    /// itself is created by the runner's EnsureMigrations step); <c>applied_at_utc</c> fills from the
    /// table's DB-clock default, and <c>content_hash</c> from the token the runner or the published script fills in.
    /// </summary>
    public abstract string MigrationStamp(string stem);

    /// <summary>
    /// The statements that install one operator view over its SELECT body. SQL Server and PostgreSQL
    /// replace in place, which keeps grants and any DBA view selecting from it; PostgreSQL's replace also
    /// requires every existing column to keep its name, order, and type, so a view change may only append
    /// columns. SQLite has no in-place replace, so it drops and creates.
    /// </summary>
    public abstract string WrapView(string qualifiedName, string select);

    /// <summary>
    /// Provider table-type (TVP) definitions appended verbatim after the entity schema. These are
    /// request-shape table types consumed by hot-path routines (enqueue / completion / schedule batches),
    /// not domain entities, so they live as a dialect literal rather than in the entity model that
    /// drives the data-model docs. Null when the provider needs none (Postgres uses typed arrays).
    /// </summary>
    public virtual string? TrailingTypeDefinitions => null;

    /// <summary>
    /// When true, <see cref="SqlSchemaEmitter.EmitFullSchema"/> emits every <see cref="PostTableSeed"/> after all tables,
    /// types, routines, and views (right before the migration stamp), so no DML opens a transaction while DDL still runs.
    /// </summary>
    public virtual bool EmitSeedsAfterDdl => false;

    /// <summary>
    /// Bootstrap rows emitted after a given table's DDL (or after all DDL when <see cref="EmitSeedsAfterDdl"/> is true),
    /// without a trailing terminator (the emitter appends it). Only the <c>namespaces</c> table returns a value: the
    /// reserved system namespace (id 1, 'sys') that cross-namespace audit events reference. Generated here rather than
    /// hand-appended so <c>schema reset</c> + <c>add</c> reproduces it. Null for every other table.
    /// </summary>
    public virtual string? PostTableSeed(string tableName) => null;
}
