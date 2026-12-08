namespace Acta;

/// <summary>
/// Park admission outcome: <c>Action</c> uses the <c>ControlAction</c> ids (1 = the command is now the
/// pending one, 3 = rejected while another is pending), and <c>PendingSinceUtc</c> is the pending
/// command's park instant - the age the rejection reports to the operator.
/// </summary>
[DbProjection]
internal sealed class ParkOutboxSignalResponse
{
    public readonly byte Action;
    public readonly DateTime? PendingSinceUtc;

    public ParkOutboxSignalResponse(byte Action, DateTime? PendingSinceUtc)
    {
        this.Action = Action;
        this.PendingSinceUtc = PendingSinceUtc;
    }
}
