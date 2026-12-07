namespace Acta;

/// <summary>A job's current status, returned by <see cref="IJobs.GetStatusAsync"/>.</summary>
/// <param name="Status">The job's current status.</param>
public sealed record GetJobStatusResponse(JobStatusCode Status);
