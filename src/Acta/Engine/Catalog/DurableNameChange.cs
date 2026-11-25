namespace Acta;

/// <summary>
/// One durable name a build adds or removes, or one step whose guard it changes: <see cref="Change"/> is
/// <see cref="Added"/>, <see cref="Removed"/>, or <see cref="Guard"/>, and a guard is <c>none</c> for a step without one.
/// </summary>
internal sealed record DurableNameChange(string Change, string Kind, string Name, string? StoredGuard, string? BuildGuard)
{
    public const string Added = "added";
    public const string Removed = "removed";
    public const string Guard = "guard";
}
