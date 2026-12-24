using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Acta;

/// <summary>
/// Applies and verifies a provider assembly's <c>M{yyyyMMddHHmmss}_{name}.sql</c> migrations. Each file records its own
/// history row, so the runner only decides which files run and fills in each file's content hash; the dialect token
/// selects the bootstrap operations.
/// </summary>
internal static partial class SchemaMigrations
{
    internal const int CommandTimeoutSeconds = 120;

    // A baseline's stem is its datetime prefix and the name init, so a migration named cache_init is not one.
    private static readonly int BaselineStemLength = "M00000000000000_init".Length;

    /// <summary>
    /// Applies every shipped migration with no history row, in stem order, in one <paramref name="install"/> transaction
    /// under the per-schema lock, so concurrent bootstrappers serialize, and returns the names it applied.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyAsync(
        DbConnection conn,
        string schemaName,
        string dialectToken,
        Assembly providerAssembly,
        InstallTransaction install,
        CancellationToken ct
    )
    {
        var migrations = Discover(providerAssembly);
        var schema = Operations(conn, schemaName, dialectToken, providerAssembly);

        // Disposing the uncommitted transaction rolls it back. SqlClient skips one the server already ended, a deadlock
        // victim's or a killed session's, where an explicit rollback would throw over the error that ended it.
        await using var tx = await BeginInstallAsync(conn, install, ct);
        await schema.AcquireSchemaLockAsync(tx, schemaName, ct);
        if (install.CreateSchemaAsync is { } createSchema)
        {
            await createSchema(tx, schemaName, ct);
        }
        await schema.EnsureMigrationsAsync(tx, ct);
        var applied = (await schema.ListAppliedMigrationsAsync(tx, ct)).Names;
        RefuseForeignBaseline(migrations, applied, dialectToken);

        var pending = migrations.Where(m => !applied.Contains(m.Name)).ToList();
        foreach (var migration in pending)
        {
            var script = SchemaQualifier
                .Render(migration.Template, dialectToken, schemaName)
                .Replace(SchemaMigration.ContentHashToken, $"'{migration.ContentHash}'", StringComparison.Ordinal);
            foreach (var batch in SplitOnGo(script))
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = batch;
                cmd.CommandTimeout = CommandTimeoutSeconds;
                // Every result is read to its last row. Microsoft.Data.Sqlite runs a statement only as far as it is read:
                // one that fails after an earlier statement returned a row, or on a row after its first, raises only when
                // that row is reached, and ExecuteNonQuery skips the rest without an error.
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                do
                {
                    while (await reader.ReadAsync(ct)) { }
                } while (await reader.NextResultAsync(ct));
            }
        }

        if (pending.Count > 0 && install.FinishAsync is { } finish)
        {
            await finish(schemaName, ct);
        }

        await CommitInstallAsync(conn, tx, install, ct);
        return pending.ConvertAll(m => m.Name);
    }

    /// <summary>
    /// The read-only check every provider bootstrap runs: the history must hold a row for every migration this build ships.
    /// No lock, no transaction, no writes; the caller owns the open connection.
    /// </summary>
    public static async Task PreflightAsync(
        DbConnection conn,
        string schemaName,
        string dialectToken,
        Assembly providerAssembly,
        CancellationToken ct
    )
    {
        IReadOnlySet<string> applied;
        try
        {
            applied = (
                await Operations(conn, schemaName, dialectToken, providerAssembly).ListAppliedMigrationsAsync(transaction: null, ct)
            ).Names;
        }
        catch (DbException ex)
        {
            // Whatever stopped the read - no table, no schema, no privilege - the operator's next step is the same:
            // provision, or point the host at the right schema and principal. The provider's message tells which.
            throw NotProvisioned(schemaName, dialectToken, ex);
        }

        Verify(Discover(providerAssembly), applied, dialectToken);
    }

    /// <summary>
    /// Creates a producer's outbox table when it is missing, or repairs missing outbox indexes and table settings when
    /// incomplete, in one <paramref name="install"/> transaction under the database's outbox installer lock, and returns
    /// whether it ran <paramref name="script"/>. <paramref name="script"/> is CreateOutboxScript's for the same names.
    /// </summary>
    public static async Task<bool> ApplyOutboxAsync(
        DbConnection conn,
        string dialectToken,
        Assembly providerAssembly,
        string table,
        string? schema,
        string script,
        InstallTransaction install,
        CancellationToken ct,
        Func<Exception, bool>? isTransientPostCommitRead = null
    )
    {
        var outbox = new SchemaOperations(
            conn,
            new SqlResourceCatalog(providerAssembly, dialectToken, schema, table),
            CommandTimeoutSeconds
        );
        var tx = await BeginInstallAsync(conn, install, ct);
        try
        {
            await outbox.AcquireOutboxLockAsync(tx, ct);

            if ((await outbox.GetOutboxTableAsync(tx, ct)).IsComplete)
            {
                return false;
            }

            await using var create = conn.CreateCommand();
            create.Transaction = tx;
            create.CommandText = script;
            create.CommandTimeout = CommandTimeoutSeconds;
            await create.ExecuteNonQueryAsync(ct);

            if (!install.VerifyAfterCommit && !(await outbox.GetOutboxTableAsync(tx, ct)).IsComplete)
            {
                throw IncompleteOutbox(table, schema);
            }

            await CommitInstallAsync(conn, tx, install, ct);
        }
        finally
        {
            await tx.DisposeAsync();
        }

        if (install.VerifyAfterCommit)
        {
            // CockroachDB materializes deferred schema mutations (including pg_index.indisvalid) at COMMIT. Isolate any
            // transient conflict on this read so a committed install never re-enters an outer DDL retry loop.
            var complete = isTransientPostCommitRead is null
                ? (await outbox.GetOutboxTableAsync(transaction: null, ct)).IsComplete
                : await DeadlockRetry.RunAsync(
                    async token => (await outbox.GetOutboxTableAsync(transaction: null, token)).IsComplete,
                    isTransientPostCommitRead,
                    maxAttempts: 3,
                    ct
                );
            if (!complete)
            {
                throw IncompleteOutbox(table, schema);
            }
        }

        return true;
    }

    private static InvalidOperationException IncompleteOutbox(string table, string? schema) =>
        new(
            $"The outbox table '{OutboxIdentifier.Qualify(table, schema)}' is still incomplete after running the outbox DDL script; "
                + "check for a conflicting view, materialized view, disabled or invalid index, or another table holding one of the outbox index names."
        );

    private static async Task<DbTransaction> BeginInstallAsync(DbConnection conn, InstallTransaction install, CancellationToken ct)
    {
        var tx = await conn.BeginTransactionAsync(install.Isolation, ct);
        if (install.PrepareAsync is not { } prepare)
        {
            return tx;
        }

        try
        {
            await prepare(tx, ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    private static async Task CommitInstallAsync(DbConnection conn, DbTransaction tx, InstallTransaction install, CancellationToken ct)
    {
        if (!install.CommitAsStatement)
        {
            await tx.CommitAsync(ct);
            return;
        }

        await using var commit = conn.CreateCommand();
        commit.Transaction = tx;
        commit.CommandText = "COMMIT";
        commit.CommandTimeout = CommandTimeoutSeconds;
        await commit.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Fails naming every shipped migration the history has no row for. Rows this build does not ship are tolerated: an
    /// older worker against a newer database is a supported deployment shape.
    /// </summary>
    internal static void Verify(IReadOnlyList<SchemaMigration> shipped, IReadOnlySet<string> applied, string dialectToken)
    {
        RefuseForeignBaseline(shipped, applied, dialectToken);
        var missing = shipped.Where(m => !applied.Contains(m.Name)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        // Named individually rather than as a count: the operator's next action is to apply exactly these, and the names
        // are what make a partially applied provisioning run recognizable.
        throw new InvalidOperationException(
            $"This database is missing {(missing.Count == 1 ? "migration" : "migrations")} "
                + $"{string.Join(", ", missing.Select(m => m.Name))}, which this build of Acta ships and requires. Apply "
                + $"{(missing.Count == 1 ? "it" : "them")} before starting workers, under a principal that may run DDL: "
                + $"{HowToApply(dialectToken)}. Migrations are never applied at startup while MigrateOnStartup is false."
        );
    }

    /// <summary>
    /// Fails when the history names a baseline this build does not ship. Release candidates before 1.0 re-cut the
    /// baseline under new names, and every baseline statement is existence-guarded, so this build's baseline applied
    /// over another's would change nothing and leave that cut's schema in place.
    /// </summary>
    internal static void RefuseForeignBaseline(IReadOnlyList<SchemaMigration> shipped, IReadOnlySet<string> applied, string dialectToken)
    {
        var foreign = applied
            .Where(name => name.Length == BaselineStemLength && name.EndsWith("_init", StringComparison.Ordinal))
            .Where(name => !shipped.Any(m => m.Name == name))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (foreign.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"This database was provisioned from baseline {string.Join(", ", foreign)}, and this build of Acta ships "
                + $"{shipped[0].Name}. Release candidates before 1.0 re-cut the baseline, and nothing translates one into "
                + "another. Let that candidate finish its work first, then drop what Acta created here and nothing else, "
                + $"and provision it again: {HowToApply(dialectToken)}. The release notes of 1.0.0 give the steps."
        );
    }

    /// <summary>
    /// The history the connected principal can read is not there: the schema was never provisioned, the host is pointed
    /// at the wrong database or schema name, or the principal cannot read it. <paramref name="cause"/> is the failed read.
    /// </summary>
    internal static InvalidOperationException NotProvisioned(string schemaName, string dialectToken, DbException? cause = null) =>
        new(
            $"The Acta schema is not provisioned: schema '{schemaName}' has no migrations table this principal can read. "
                + $"Apply the migrations under a principal that may run DDL: {HowToApply(dialectToken)}. Where this "
                + "application may run DDL, MigrateOnStartup does it at startup. If the schema does exist, the host is "
                + "pointed at the wrong database or the wrong schema name, or this principal cannot read it."
                + (cause is null ? "" : $" The database said: {cause.Message}"),
            cause
        );

    /// <summary>
    /// The assembly's <c>Migrations</c> resources, in stem order: the fixed-width datetime prefix makes ordinal
    /// order the apply order.
    /// </summary>
    public static IReadOnlyList<SchemaMigration> Discover(Assembly assembly)
    {
        var assemblyName = assembly.GetName().Name!;
        var prefix = assemblyName + ".Migrations.";
        var found = new List<SchemaMigration>();

        foreach (var (logicalName, content) in SqlResourceBundle.Read(assembly, assemblyName + SqlResourceBundle.MigrationsSuffix))
        {
            if (!logicalName.StartsWith(prefix, StringComparison.Ordinal) || !logicalName.EndsWith(".sql", StringComparison.Ordinal))
            {
                continue;
            }

            found.Add(new SchemaMigration(logicalName[prefix.Length..^".sql".Length], content));
        }

        return found.Count == 0
            ? throw new InvalidOperationException(
                $"No migration scripts found under Migrations in {assemblyName}. "
                    + "The provider package must embed its complete Migrations/*.sql sequence."
            )
            : InApplyOrder(found);
    }

    /// <summary>
    /// The migrations in stem order, refusing two that share a name: a name is used once, so a stem's name part alone
    /// says which change it carries.
    /// </summary>
    internal static IReadOnlyList<SchemaMigration> InApplyOrder(IEnumerable<SchemaMigration> migrations)
    {
        var ordered = migrations.OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
        var duplicate = ordered
            .GroupBy(m => m.Name["M00000000000000_".Length..], StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1);
        return duplicate is null
            ? ordered
            : throw new InvalidOperationException(
                $"Migrations {string.Join(" and ", duplicate.Select(m => m.Name))} share the name '{duplicate.Key}'. "
                    + "A migration name is used once; the provider package ships an inconsistent Migrations/*.sql sequence."
            );
    }

    private static SchemaOperations Operations(DbConnection conn, string schemaName, string dialectToken, Assembly providerAssembly) =>
        new(conn, new SqlResourceCatalog(providerAssembly, dialectToken, schemaName), CommandTimeoutSeconds);

    /// <summary>The three ways to apply, as every refusal names them.</summary>
    internal static string HowToApply(string dialectToken) =>
        $"run this app with the arguments 'jobs migrate' ('dotnet run -- jobs migrate' from its project; {ActaBuilder.CliVerbNeeds}), "
        + $"call {MigrationsClass(dialectToken)}.ApplyAsync, or run the published script docs/reference/schema-{dialectToken}.sql"
        + (dialectToken == "pg" ? " (schema-cockroach.sql on CockroachDB)" : "");

    private static string MigrationsClass(string dialectToken) =>
        dialectToken switch
        {
            "pg" => "PostgresMigrations",
            "mssql" => "SqlServerMigrations",
            "sqlite" => "SqliteMigrations",
            _ => throw new ArgumentOutOfRangeException(nameof(dialectToken), dialectToken, "Acta ships no provider for this dialect."),
        };

    /// <summary>
    /// The script's batches: split on lines holding only <c>GO</c>, trimmed, empty ones dropped. Every dialect's migrations
    /// pass through it; only SQL Server's carry <c>GO</c> lines. Don't put a bare <c>GO</c> line inside a string literal.
    /// </summary>
    internal static IEnumerable<string> SplitOnGo(string script) =>
        GoSeparatorRegex().Split(script).Select(batch => batch.Trim()).Where(batch => batch.Length > 0);

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GoSeparatorRegex();
}

/// <summary>
/// One discovered migration: its file stem, which its history row records, and its <c>{{schema}}</c>-templated body.
/// </summary>
internal sealed class SchemaMigration
{
    public readonly string Name;
    public readonly string Template;

    public SchemaMigration(string Name, string Template)
    {
        this.Name = Name;
        this.Template = Template;
    }

    /// <summary>
    /// What a migration's history row writes for <c>content_hash</c>: the runner fills in <see cref="ContentHash"/>, and
    /// the published script, which is applied by hand, NULL.
    /// </summary>
    public const string ContentHashToken = "{{content_hash}}";

    /// <summary>
    /// Lowercase hex SHA-256 of the file as shipped: its UTF-8 bytes with every CRLF made LF, before any token is filled
    /// in, so a checkout with CRLF endings hashes as one with LF.
    /// </summary>
    public string ContentHash =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Template.Replace("\r\n", "\n", StringComparison.Ordinal))));
}
