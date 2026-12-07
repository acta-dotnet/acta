namespace Acta;

/// <summary>Every step of the job that has already succeeded, with its stored result payload.</summary>
internal sealed record ListSucceededJobStepsResponse(IReadOnlyList<ListSucceededJobStepsItem> Steps);
