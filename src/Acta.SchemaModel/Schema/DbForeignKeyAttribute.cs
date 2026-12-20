namespace Acta;

/// <summary>
/// Class-level enforced foreign key. Each is weighed alone: what it can refuse against what its check costs every
/// write of the referencing row. A key refuses something only where the row it names can be deleted, as a job, a
/// schedule and a lane can; a namespace, a definition and a tenant never are, so only rows written rarely are keyed
/// to those. The policy, key by key, is in <c>docs/operator-guide.md</c>, "Foreign-key policy".
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
internal sealed class DbForeignKeyAttribute : Attribute
{
    /// <summary>
    /// Constraint name; must carry the `fk_` prefix.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The referenced entity type.
    /// </summary>
    public required Type Target { get; init; }

    /// <summary>
    /// Snake_case column name on the target entity (validated against the target's [DbColumn] declarations).
    /// </summary>
    public required string TargetColumn { get; init; }

    /// <summary>
    /// Snake_case local column name on the declaring entity.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Provider <c>ON DELETE</c> action. Every key Acta declares keeps the default: the operation that deletes a
    /// row deletes the rows that reference it first.
    /// </summary>
    public DbForeignKeyAction OnDelete { get; init; } = DbForeignKeyAction.NoAction;
}
