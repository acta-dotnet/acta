namespace Acta;

/// <summary>
/// One multi-column CHECK constraint declared on an entity. <see cref="Sql"/> references column
/// names lexically; validation is the emitter's job, not the runtime's.
/// </summary>
internal sealed class DbCheckSpec
{
    /// <summary>Constraint name; must carry the <c>ck_</c> prefix.</summary>
    public readonly string Name;

    /// <summary>
    /// Provider-agnostic boolean expression (e.g.,
    /// <c>"input_format_id = 0 AND input IS NULL OR input_format_id &lt;&gt; 0 AND input IS NOT NULL"</c>).
    /// </summary>
    public readonly string Sql;

    public DbCheckSpec(string Name, string Sql)
    {
        this.Name = Name;
        this.Sql = Sql;
    }
}
