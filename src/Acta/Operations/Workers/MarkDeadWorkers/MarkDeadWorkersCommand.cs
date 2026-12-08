namespace Acta;

/// <summary>How long past its own expiry a live worker is left before the sweep marks it dead.</summary>
internal sealed class MarkDeadWorkersCommand
{
    public readonly int PastExpirySeconds;

    public MarkDeadWorkersCommand(int PastExpirySeconds)
    {
        this.PastExpirySeconds = PastExpirySeconds;
    }
}
