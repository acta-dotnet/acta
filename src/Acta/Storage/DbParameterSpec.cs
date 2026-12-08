namespace Acta;

/// <summary>
/// One bound parameter for a provider command. Production code binds through
/// <c>dialect.CreateParameter(ActaSchema..., value)</c> so generated metadata owns name, kind,
/// and width; code that needs the spec itself (a parameter list) calls <c>DbParams.For</c>.
/// </summary>
internal sealed class DbParameterSpec
{
    public readonly string Name;
    public readonly object? Value;
    public readonly DbKind Kind;
    public readonly int? Size;

    public DbParameterSpec(string Name, object? Value, DbKind Kind, int? Size = null)
    {
        this.Name = Name;
        this.Value = Value;
        this.Kind = Kind;
        this.Size = Size;
    }
}
