namespace Acta;

/// <summary>Validated sleep arm/consume under the attempt's fence; exactly one of the two due-instant inputs is set.</summary>
internal sealed class ArmOrConsumeJobSleepTimerCommand
{
    public readonly ExecutionFence Fence;
    public readonly string Name;
    public readonly int? DelaySeconds;
    public readonly DateTime? ResumeAtUtc;

    public ArmOrConsumeJobSleepTimerCommand(ExecutionFence Fence, string Name, int? DelaySeconds, DateTime? ResumeAtUtc)
    {
        this.Fence = Fence;
        this.Name = Name;
        this.DelaySeconds = DelaySeconds;
        this.ResumeAtUtc = ResumeAtUtc;
    }
}
