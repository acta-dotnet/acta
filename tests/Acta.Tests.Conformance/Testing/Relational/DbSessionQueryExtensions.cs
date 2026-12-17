using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Acta.Tests.Conformance.Testing;

namespace Acta.Testing;

/// <summary>Test-only fluent access to the relational entity model.</summary>
internal static class DbSessionQueryExtensions
{
    public static DbFrom<TEntity> From<TEntity>(this IDbSession session)
        where TEntity : class, IEntity => new(session);
}

/// <summary>
/// Fluent reader/writer accessor over Acta's generated table metadata: composes reads
/// (<c>Where/ToListAsync/etc.</c>) and writes (<c>UpdateOnlyAsync/DeleteAsync/InsertAsync</c>)
/// against the generator-emitted <see cref="DbEntitySpec"/> (<c>ActaEntitySchema.For&lt;TEntity&gt;()</c>)
/// rather than runtime attribute reflection. Writes source their WHERE from the accumulated
/// <see cref="Where"/> filter and require it. Unlike named
/// operations, <c>From&lt;T&gt;</c> writes (<see cref="InsertAsync{TKey}"/>, <see cref="UpdateOnlyAsync"/>,
/// <see cref="DeleteAsync"/>) run on a raw connection with no transaction; they share the session's
/// bounded deadlock retry so fixture writes survive being picked as a victim under parallel tests.
/// </summary>
internal sealed class DbFrom<TEntity>
    where TEntity : class, IEntity
{
    private readonly IDbSession _session;
    private readonly DbEntitySpec _entity;
    private readonly List<LambdaExpression> _where = [];

    internal DbFrom(IDbSession session)
    {
        _session = session;
        _entity = ActaEntitySchema.For<TEntity>();
    }

    public DbFrom<TEntity> Where(Expression<Func<TEntity, bool>> predicate)
    {
        _where.Add(predicate);
        return this;
    }

    public Task<IReadOnlyList<TEntity>> ToListAsync(CancellationToken ct) =>
        ReadAsync<IReadOnlyList<TEntity>>(
            AppendSelect,
            async (cmd, token) =>
            {
                await using var reader = await cmd.ExecuteReaderAsync(token);
                var list = new List<TEntity>();
                while (await reader.ReadAsync(token))
                {
                    list.Add(EntityBinder.Bind<TEntity>(reader));
                }
                return list;
            },
            ct
        );

    public Task<TEntity?> SingleOrDefaultAsync(CancellationToken ct) =>
        ReadAsync<TEntity?>(
            AppendSelect,
            async (cmd, token) =>
            {
                await using var reader = await cmd.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token))
                {
                    return null;
                }
                var first = EntityBinder.Bind<TEntity>(reader);
                return await reader.ReadAsync(token)
                    ? throw new InvalidOperationException($"SingleOrDefaultAsync on {typeof(TEntity).Name} matched more than one row.")
                    : first;
            },
            ct
        );

    public Task<int> CountAsync(CancellationToken ct) =>
        ReadAsync(
            (sb, _) => sb.Append("SELECT COUNT(*) FROM ").Append(QualifyTable()),
            async (cmd, token) => Convert.ToInt32(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture),
            ct
        );

    /// <summary>
    /// Update only the columns assigned in <paramref name="set"/> (a <c>() =&gt; new T { Col = value }</c>
    /// member-init) for rows matching the accumulated <see cref="Where"/> filter. Returns the number of
    /// rows affected. A write with no filter throws.
    /// </summary>
    public Task<int> UpdateOnlyAsync(Expression<Func<TEntity>> set, CancellationToken ct) =>
        WriteAsync(
            (sb, cmd) =>
            {
                var seek = SeeksKeys();
                sb.Append("UPDATE ").Append(seek ? SeekAlias : QualifyTable()).Append(" SET ");
                DbSetClauseBuilder.Append(set.Body, _entity, _session.Provider, sb, cmd);
                if (seek)
                {
                    sb.Append(" FROM ").Append(QualifyTable()).Append(SeekHint);
                }
            },
            ct
        );

    /// <summary>
    /// Delete rows matching the accumulated <see cref="Where"/> filter. Returns the number of rows
    /// affected. A write with no filter throws.
    /// </summary>
    public Task<int> DeleteAsync(CancellationToken ct) =>
        WriteAsync(
            (sb, _) =>
            {
                var seek = SeeksKeys();
                sb.Append(seek ? $"DELETE {SeekAlias} FROM " : "DELETE FROM ").Append(QualifyTable()).Append(seek ? SeekHint : "");
            },
            ct
        );

    /// <summary>
    /// Insert <paramref name="entity"/>, omitting the DB-assigned identity column and any server-default
    /// columns, and return the key. When the entity has a DB-assigned identity the value is read back
    /// (<c>RETURNING</c> / <c>OUTPUT inserted</c>); otherwise the entity's own <c>Id</c> is returned.
    /// </summary>
    public Task<TKey> InsertAsync<TKey>(TEntity entity, CancellationToken ct)
    {
        return entity is not IEntity<TKey>
            ? throw new InvalidOperationException(
                $"InsertAsync<{typeof(TKey).Name}> does not match {typeof(TEntity).Name}'s key type; "
                    + "TKey must be the entity's IEntity<TId> argument."
            )
            : _session.RunWithRetryAsync(token => InsertCoreAsync<TKey>(entity, token), ct);
    }

    private async Task<TKey> InsertCoreAsync<TKey>(TEntity entity, CancellationToken ct)
    {
        await using var conn = await _session.OpenConnectionAsync(ct);
        // An explicit transaction, so an attempt that fails anywhere, its commit included, rolls back whole
        // and the retry starts clean: an autocommit INSERT ... RETURNING on SQLite once reported a transient
        // failure yet left its row for the retry to collide with.
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var sb = new StringBuilder();

        DbColumnSpec? identity = null;
        var columns = new List<DbColumnSpec>();
        foreach (var col in _entity.Columns)
        {
            if (col.IsIdentity)
            {
                identity = col;
                continue;
            }
            if (col.HasServerDefault || col.IsGenerated)
            {
                continue;
            }
            columns.Add(col);
        }

        sb.Append("INSERT INTO ").Append(QualifyTable()).Append(" (").AppendJoin(", ", columns.Select(c => c.Name)).Append(')');

        if (identity is not null && _session.Provider == DbProvider.SqlServer)
        {
            sb.Append(" OUTPUT inserted.").Append(identity.Name);
        }

        sb.Append(" VALUES (");
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            var name = "@i" + i.ToString(CultureInfo.InvariantCulture);
            sb.Append(name);
            var (value, clrType) = ReadProperty(entity, columns[i].ClrPropertyName);
            cmd.AddParameter(name, value, clrType, _session.Provider);
        }
        sb.Append(')');

        if (identity is not null && _session.Provider is DbProvider.Postgres or DbProvider.Sqlite)
        {
            sb.Append(" RETURNING ").Append(identity.Name);
        }

        cmd.CommandText = sb.ToString();

        if (identity is null)
        {
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return ((IEntity<TKey>)entity).Id;
        }
        var scalar = await cmd.ExecuteScalarAsync(ct);
        await tx.CommitAsync(ct);
        return (TKey)Convert.ChangeType(scalar!, typeof(TKey), CultureInfo.InvariantCulture);
    }

    private void RequireFilter()
    {
        if (_where.Count == 0)
        {
            throw new InvalidOperationException($"{typeof(TEntity).Name} write has no Where filter.");
        }
    }

    private static (object? Value, Type Type) ReadProperty(object entity, string propertyName)
    {
        var pi = entity.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                $"Entity '{entity.GetType().Name}' has no property '{propertyName}' for column mapping."
            );
        return (pi.GetValue(entity), pi.PropertyType);
    }

    /// <summary>A write under the session's transient-conflict retry, each attempt on a connection of its own.</summary>
    private Task<int> WriteAsync(Action<StringBuilder, DbCommand> head, CancellationToken ct)
    {
        RequireFilter();
        return _session.RunWithRetryAsync(token => RunAsync(head, static (cmd, t) => cmd.ExecuteNonQueryAsync(t), token), ct);
    }

    /// <summary>
    /// A read of the last committed rows. On SQL Server with read-committed snapshot off it runs under snapshot
    /// isolation, so it reads what it reads with the option on: a spec's own look at the ledger then neither waits on
    /// a row another spec holds nor deadlocks with a writer, and the product's statements alone run on locking reads.
    /// </summary>
    private async Task<T> ReadAsync<T>(
        Action<StringBuilder, DbCommand> head,
        Func<DbCommand, CancellationToken, Task<T>> run,
        CancellationToken ct
    )
    {
        if (_session.Provider != DbProvider.SqlServer || !IntegrationConfig.SqlServerRcsiOff)
        {
            return await RunAsync(head, run, ct);
        }

        await using var conn = await _session.OpenConnectionAsync(ct);
        try
        {
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Snapshot, ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            Compose(cmd, head);
            var result = await run(cmd, ct);
            await tx.CommitAsync(ct);
            return result;
        }
        finally
        {
            // The level outlives its transaction on the session, and the pool hands the session to the product next.
            if (conn.State == ConnectionState.Open)
            {
                await using var reset = conn.CreateCommand();
                reset.CommandText = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED";
                await reset.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>Runs the statement <paramref name="head"/> starts and the accumulated filter ends, on a connection of its own.</summary>
    private async Task<T> RunAsync<T>(
        Action<StringBuilder, DbCommand> head,
        Func<DbCommand, CancellationToken, Task<T>> run,
        CancellationToken ct
    )
    {
        await using var conn = await _session.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        Compose(cmd, head);
        return await run(cmd, ct);
    }

    private void Compose(DbCommand cmd, Action<StringBuilder, DbCommand> head)
    {
        var sb = new StringBuilder();
        head(sb, cmd);
        AppendWhere(sb, cmd);
        cmd.CommandText = sb.ToString();
    }

    private void AppendSelect(StringBuilder sb, DbCommand _) =>
        sb.Append("SELECT ").AppendJoin(", ", _entity.Columns.Select(c => c.Name)).Append(" FROM ").Append(QualifyTable());

    private void AppendWhere(StringBuilder sb, DbCommand cmd)
    {
        if (_where.Count == 0)
        {
            return;
        }
        sb.Append(" WHERE ");
        var counter = 0;
        for (var i = 0; i < _where.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" AND ");
            }
            var lambda = _where[i];
            var visitor = new WhereVisitor(_entity, (ParameterExpression)lambda.Parameters[0], _session.Provider, sb, cmd, counter);
            visitor.Render(lambda.Body);
            counter = visitor.ParamCounter;
        }
    }

    /// <summary>The name a write gives its table when it asks SQL Server to seek, which the server refuses on the target itself.</summary>
    private const string SeekAlias = "t0";

    private const string SeekHint = " " + SeekAlias + " WITH (FORCESEEK)";

    /// <summary>
    /// Whether a write asks SQL Server to seek: when a filter ANDs in a key list on the primary key's leading column,
    /// which the server can plan as a scan of the shared table under update locks, waiting behind rows other specs hold.
    /// A key list always has that index to seek, so the hint cannot fail the statement; any other filter gets none.
    /// </summary>
    private bool SeeksKeys() =>
        _session.Provider == DbProvider.SqlServer && _where.Exists(w => Conjuncts(w.Body).Any(c => IsKeyList(c, w.Parameters[0])));

    private static IEnumerable<Expression> Conjuncts(Expression e) =>
        e is BinaryExpression { NodeType: ExpressionType.AndAlso } both ? Conjuncts(both.Left).Concat(Conjuncts(both.Right)) : [e];

    private bool IsKeyList(Expression e, ParameterExpression row) =>
        e is MethodCallExpression { Method.Name: "Contains" } call
        && (call.Object is null ? call.Arguments.Count == 2 : call.Arguments.Count == 1)
        && (call.Object is null ? call.Arguments[1] : call.Arguments[0]) is MemberExpression { Expression: var owner } member
        && owner == row
        && _entity.FindByClrProperty(member.Member.Name)?.Name == _entity.PrimaryKey.Columns[0];

    private string QualifyTable() => SchemaQualifier.Qualify(_session.Provider, _session.Schema, _entity.TableName);
}

/// <summary>
/// Translates a <c>Where</c> lambda to a SQL fragment plus bound parameters. Supports
/// <c>== != &lt; &lt;= &gt; &gt;=</c>, <c>&amp;&amp; ||</c>, null checks, and
/// <c>Enumerable.Contains</c> as <c>IN</c>; anything else throws.
/// </summary>
internal sealed class WhereVisitor(
    DbEntitySpec entity,
    ParameterExpression entityParam,
    DbProvider provider,
    StringBuilder sb,
    DbCommand command,
    int startCounter
) : ExpressionVisitor
{
    /// <summary>The entity column the predicate compares a value with while that value binds.</summary>
    private DbColumnSpec? _comparedColumn;

    public int ParamCounter { get; private set; } = startCounter;

    public void Render(Expression body) => Visit(body);

    protected override Expression VisitBinary(BinaryExpression node)
    {
        switch (node.NodeType)
        {
            case ExpressionType.AndAlso:
                sb.Append('(');
                Visit(node.Left);
                sb.Append(" AND ");
                Visit(node.Right);
                sb.Append(')');
                return node;
            case ExpressionType.OrElse:
                sb.Append('(');
                Visit(node.Left);
                sb.Append(" OR ");
                Visit(node.Right);
                sb.Append(')');
                return node;
            case ExpressionType.Equal:
            case ExpressionType.NotEqual:
            case ExpressionType.LessThan:
            case ExpressionType.LessThanOrEqual:
            case ExpressionType.GreaterThan:
            case ExpressionType.GreaterThanOrEqual:
                EmitCompare(node);
                return node;
        }
        throw new NotSupportedException($"Unsupported binary operator '{node.NodeType}' in predicate.");
    }

    private void EmitCompare(BinaryExpression node)
    {
        if (IsNullConstant(node.Right))
        {
            Visit(node.Left);
            sb.Append(node.NodeType == ExpressionType.Equal ? " IS NULL" : " IS NOT NULL");
            return;
        }
        if (IsNullConstant(node.Left))
        {
            Visit(node.Right);
            sb.Append(node.NodeType == ExpressionType.Equal ? " IS NULL" : " IS NOT NULL");
            return;
        }

        _comparedColumn = ColumnOf(node.Left) ?? ColumnOf(node.Right);
        sb.Append('(');
        Visit(node.Left);
        sb.Append(
            node.NodeType switch
            {
                ExpressionType.Equal => " = ",
                ExpressionType.NotEqual => " <> ",
                ExpressionType.LessThan => " < ",
                ExpressionType.LessThanOrEqual => " <= ",
                ExpressionType.GreaterThan => " > ",
                ExpressionType.GreaterThanOrEqual => " >= ",
                _ => throw new InvalidOperationException(),
            }
        );
        Visit(node.Right);
        sb.Append(')');
        _comparedColumn = null;
    }

    private DbColumnSpec? ColumnOf(Expression e) =>
        e is MemberExpression me && me.Expression == entityParam ? entity.FindByClrProperty(me.Member.Name) : null;

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Expression == entityParam)
        {
            var col = entity.FindByClrProperty(node.Member.Name)
                ?? throw new InvalidOperationException(
                    $"Predicate references '{entity.ClrType.Name}.{node.Member.Name}' which is not a [DbColumn] property."
                );
            sb.Append(col.Name);
            return node;
        }

        // Captured local or chained property access: evaluate to a constant and bind.
        EmitParameter(Evaluate(node), node.Type);
        return node;
    }

    protected override Expression VisitConstant(ConstantExpression node)
    {
        EmitParameter(node.Value, node.Type);
        return node;
    }

    protected override Expression VisitUnary(UnaryExpression node)
    {
        if (node.NodeType == ExpressionType.Convert || node.NodeType == ExpressionType.ConvertChecked)
        {
            Visit(node.Operand);
            return node;
        }
        if (node.NodeType == ExpressionType.Not)
        {
            sb.Append("NOT (");
            Visit(node.Operand);
            sb.Append(')');
            return node;
        }
        return base.VisitUnary(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        // Enumerable.Contains(values, j.X) or list.Contains(j.X): j.X IN (@p1, @p2, ...)
        if (node.Method.Name == "Contains")
        {
            Expression? source = null;
            Expression? item = null;
            if (node.Object is not null && node.Arguments.Count == 1)
            {
                source = node.Object;
                item = node.Arguments[0];
            }
            else if (node.Arguments.Count == 2)
            {
                source = node.Arguments[0];
                item = node.Arguments[1];
            }
            if (source is not null && item is not null && item is MemberExpression me && me.Expression == entityParam)
            {
                var col = entity.FindByClrProperty(me.Member.Name)
                    ?? throw new InvalidOperationException($"Predicate references '{me.Member.Name}' which is not a [DbColumn] property.");
                var values = (System.Collections.IEnumerable)Evaluate(source)!;
                var paramNames = new List<string>();
                _comparedColumn = col;
                foreach (var v in values)
                {
                    paramNames.Add(EmitParameterReturningName(v, v?.GetType() ?? typeof(object)));
                }
                _comparedColumn = null;
                sb.Append(col.Name).Append(" IN (").Append(string.Join(", ", paramNames)).Append(')');
                return node;
            }
        }
        throw new NotSupportedException($"Method '{node.Method.DeclaringType?.Name}.{node.Method.Name}' is not supported in predicates.");
    }

    private static bool IsNullConstant(Expression e) => e is ConstantExpression c && c.Value is null;

    private static object? Evaluate(Expression e) => Expression.Lambda(e).Compile().DynamicInvoke();

    private void EmitParameter(object? value, Type clrType)
    {
        var name = EmitParameterReturningName(value, clrType);
        sb.Append(name);
    }

    private string EmitParameterReturningName(object? value, Type clrType)
    {
        var name = "@p" + ParamCounter.ToString(CultureInfo.InvariantCulture);
        ParamCounter++;
        var p = command.AddParameter(name, value, clrType, provider);
        // SQL Server binds a string as nvarchar, and comparing a varchar column to it converts the column, so the
        // read scans the table; with read-committed snapshot off that scan share-locks every page it passes. The size
        // never falls below the value's, so a longer value is compared whole, never cut to the column's width.
        if (provider == DbProvider.SqlServer && value is string text && _comparedColumn is { Kind: DbKind.AsciiString } column)
        {
            p.DbType = System.Data.DbType.AnsiString;
            p.Size = column.Size is { } width && text.Length <= 8000 ? Math.Max(width, text.Length) : -1;
        }
        return name;
    }
}

/// <summary>
/// Translates the <c>() =&gt; new T { Col = value, ... }</c> body of an update into a
/// <c>col = @sN</c> SET fragment plus bound parameters. Each assignment's right-hand side is evaluated
/// to a value (captured locals and expressions are folded), then bound through the same coercion the
/// predicate translator uses.
/// </summary>
internal static class DbSetClauseBuilder
{
    public static void Append(Expression setBody, DbEntitySpec entity, DbProvider provider, StringBuilder sb, DbCommand cmd)
    {
        if (setBody is not MemberInitExpression init)
        {
            throw new NotSupportedException(
                "UpdateOnlyAsync set selector must be a member-init expression, e.g. () => new T { Col = value }."
            );
        }
        if (init.Bindings.Count == 0)
        {
            throw new NotSupportedException("UpdateOnlyAsync set selector assigns no columns.");
        }

        for (var i = 0; i < init.Bindings.Count; i++)
        {
            if (init.Bindings[i] is not MemberAssignment assign)
            {
                throw new NotSupportedException(
                    $"Unsupported binding '{init.Bindings[i].BindingType}' in set selector; only direct property assignments are allowed."
                );
            }
            if (i > 0)
            {
                sb.Append(", ");
            }
            var col = entity.FindByClrProperty(assign.Member.Name)
                ?? throw new InvalidOperationException(
                    $"Set selector references '{entity.ClrType.Name}.{assign.Member.Name}' which is not a [DbColumn] property."
                );

            // DbFn.UtcNow is a SQL marker: emit the server clock function, not a bound parameter.
            if (IsUtcNowMarker(assign.Expression))
            {
                if (col.Kind != DbKind.UtcInstant)
                {
                    throw new InvalidOperationException(
                        $"DbFn.UtcNow can only target a DbKind.UtcInstant column; '{col.Name}' is {col.Kind}."
                    );
                }
                sb.Append(col.Name).Append(" = ").Append(UtcNowSql(provider));
                continue;
            }

            var name = "@s" + i.ToString(CultureInfo.InvariantCulture);
            sb.Append(col.Name).Append(" = ").Append(name);

            var value = Expression.Lambda(assign.Expression).Compile().DynamicInvoke();
            cmd.AddParameter(name, value, assign.Expression.Type, provider);
        }
    }

    private static bool IsUtcNowMarker(Expression e) =>
        e is MemberExpression m && m.Member.DeclaringType == typeof(DbFn) && m.Member.Name == nameof(DbFn.UtcNow);

    private static string UtcNowSql(DbProvider provider) =>
        provider switch
        {
            DbProvider.SqlServer => "SYSUTCDATETIME()",
            DbProvider.Sqlite => "CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)",
            _ => "now()",
        };
}
