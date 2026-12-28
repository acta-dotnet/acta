namespace Acta;

/// <summary>
/// What <see cref="RaiseJobSignalResponse.Reason"/> holds when a raise was rejected. The HTTP API and the CLI write the
/// same texts.
/// </summary>
public static class SignalRejectionReasons
{
    /// <summary>The job had finished, and the signal did not already hold this value.</summary>
    public const string JobFinished = "job-finished";

    /// <summary>The signal holds another value: it keeps the one its first raise stored.</summary>
    public const string ValueDiffers = "value-differs";

    /// <summary>The job's wait for the signal has passed its deadline, whether or not the job has woken yet.</summary>
    public const string WaitExpired = "wait-expired";
}
