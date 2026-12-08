namespace Acta;

/// <summary>
/// One durable name a build adds or removes, or one step whose guard it changes: <see cref="Change"/> is
/// <see cref="Added"/>, <see cref="Removed"/>, or <see cref="Guard"/>, and a guard is <c>none</c> for a step without one.
/// </summary>
internal sealed class DurableNameChange
{
    public readonly string Change;
    public readonly string Kind;
    public readonly string Name;
    public readonly string? StoredGuard;
    public readonly string? BuildGuard;

    public DurableNameChange(string Change, string Kind, string Name, string? StoredGuard, string? BuildGuard)
    {
        this.Change = Change;
        this.Kind = Kind;
        this.Name = Name;
        this.StoredGuard = StoredGuard;
        this.BuildGuard = BuildGuard;
    }

    public const string Added = "added";
    public const string Removed = "removed";
    public const string Guard = "guard";
}
