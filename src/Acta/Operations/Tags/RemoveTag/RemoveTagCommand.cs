namespace Acta;

/// <summary>One tag name to remove from one target.</summary>
internal sealed class RemoveTagCommand
{
    public readonly TagTarget Target;
    public readonly string Name;

    public RemoveTagCommand(TagTarget Target, string Name)
    {
        this.Target = Target;
        this.Name = Name;
    }
}
