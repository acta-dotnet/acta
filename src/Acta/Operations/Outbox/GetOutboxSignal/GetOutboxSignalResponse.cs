namespace Acta;

/// <summary>The pending command parked under one inbox name.</summary>
internal sealed class GetOutboxSignalResponse
{
    public readonly CheckpointValue Signal;

    public GetOutboxSignalResponse(CheckpointValue Signal)
    {
        this.Signal = Signal;
    }
}
