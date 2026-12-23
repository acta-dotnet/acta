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

    /// <summary>
    /// Whether this change proves a step lost its at-most-once guard: the build calls it unguarded where every stored
    /// call was guarded, or guards no call of it where a stored call was guarded. A step called with several guards holds
    /// them joined by <c>/</c>, and a guard a manifest could not read, or a word this build does not know, proves nothing.
    /// </summary>
    public bool WeakensGuard
    {
        get
        {
            if (Change != Guard)
            {
                return false;
            }

            var (stored, build) = (StoredGuard!.Split('/'), BuildGuard!.Split('/'));
            return (stored.All(g => g == "at-most-once") && build.Contains("none"))
                || (stored.Contains("at-most-once") && build.All(g => g == "none"));
        }
    }

    /// <summary>The word a report shows for this change: <see cref="Change"/>, or <c>weakened</c> for a lost guard.</summary>
    public string Label => WeakensGuard ? "weakened" : Change;
}
