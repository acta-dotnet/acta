namespace Acta;

/// <summary>
/// One enforced foreign-key declaration on an entity, <see cref="Column"/> to <see cref="TargetColumn"/>
/// on <see cref="Target"/> with the provider's <see cref="OnDelete"/> action; the name carries the
/// <c>fk_</c> prefix. Acta declares enforced FKs only where the child row's lifetime is bounded by the parent's
/// (<c>docs/architecture-decisions.md</c>, "Storage and naming").
/// </summary>
internal sealed class DbForeignKeySpec
{
    public readonly string Name;
    public readonly string Column;
    public readonly Type Target;
    public readonly string TargetColumn;
    public readonly DbForeignKeyAction OnDelete;

    public DbForeignKeySpec(string Name, string Column, Type Target, string TargetColumn, DbForeignKeyAction OnDelete)
    {
        this.Name = Name;
        this.Column = Column;
        this.Target = Target;
        this.TargetColumn = TargetColumn;
        this.OnDelete = OnDelete;
    }
}
