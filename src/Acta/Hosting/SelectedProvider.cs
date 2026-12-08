namespace Acta;

/// <summary>Provider-neutral runtime facts supplied by the selected durable provider package.</summary>
internal sealed class SelectedProvider
{
    public readonly DbProvider Provider;

    public SelectedProvider(DbProvider Provider)
    {
        this.Provider = Provider;
    }
}
