namespace Acta;

/// <summary>
/// Where an enqueue goes: the namespace, the job name, and the wire format the job's input serializes to.
/// </summary>
internal readonly record struct JobRoute(string Namespace, string JobName, JobPayloadFormat InputFormat);
