namespace Acta;

/// <summary>Every step of the job that has already succeeded, with its stored result payload.</summary>
internal sealed class ListSucceededJobStepsResponse
{
    public IReadOnlyList<ListSucceededJobStepsItem> Steps { get; init; }

    public ListSucceededJobStepsResponse(IReadOnlyList<ListSucceededJobStepsItem> Steps)
    {
        this.Steps = Steps;
    }
}
