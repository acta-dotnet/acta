namespace Acta;

/// <summary>
/// What a job control transition writes onto its event: the operator principal (null on a system path), the
/// <see cref="EventReason"/> when the code does not imply it, the human message, and the signal a raise names. A null
/// <c>ExpectedVersion</c> writes unconditionally.
/// </summary>
internal sealed class JobControlInput
{
    public readonly string? Actor;
    public readonly string? Reason;
    public readonly string? Message;
    public readonly long? ExpectedVersion;
    public readonly string? Signal;

    public JobControlInput(string? Actor, string? Reason, string? Message, long? ExpectedVersion = null, string? Signal = null)
    {
        this.Actor = Actor;
        this.Reason = Reason;
        this.Message = Message;
        this.ExpectedVersion = ExpectedVersion;
        this.Signal = Signal;
    }

    /// <summary>The event's JSON details: the reason and the signal, or null when it has neither.</summary>
    public byte[]? Details => EventDetails.Write(("reason", Reason), ("signal", Signal));
}
