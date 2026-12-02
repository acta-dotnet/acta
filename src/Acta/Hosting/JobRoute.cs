namespace Acta;

/// <summary>
/// Where an enqueue goes: the namespace, the job name, and the wire format the job's input serializes to.
/// </summary>
internal readonly record struct JobRoute(string Namespace, string JobName, JobPayloadFormat InputFormat)
{
    /// <summary>
    /// Refuses the route of a default call, or of a contract built by hand with a blank name. Every path that takes a
    /// call checks it before the input, since a default call has no input either and this message says what is wrong.
    /// </summary>
    public void ThrowIfUninitialized()
    {
        if (string.IsNullOrWhiteSpace(Namespace) || string.IsNullOrWhiteSpace(JobName))
        {
            throw new ArgumentException("The call is uninitialized (default); use the manifest's generated call.");
        }
    }
}
