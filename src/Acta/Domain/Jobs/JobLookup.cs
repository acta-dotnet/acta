using System.Buffers.Binary;
using System.Globalization;

namespace Acta;

/// <summary>
/// Lookup key for the read surface of <see cref="IJobs"/>. Carries the public <see cref="JobRef"/>,
/// a <c>(JobNamespace, IdempotencyKey)</c> pair that resolves to the root <c>job</c> row (root only,
/// parent_job_id IS NULL), the <c>(JobNamespace, JobName)</c> of a permanent job, or the database-local numeric
/// <see cref="JobId"/>. Construct via <see cref="ByRef"/>, <see cref="ByIdempotencyKey"/>, <see cref="Permanent"/>, or
/// <see cref="ById"/>; implicit conversions exist for <see cref="JobRef"/> and <see cref="EnqueueJobResponse"/>.
/// </summary>
public readonly record struct JobLookup
{
    private JobLookup(JobLookupKind kind, long jobId, string? jobNamespace, string? idempotencyKey, JobRef jobRef, string? jobName = null)
    {
        Kind = kind;
        JobId = jobId;
        JobNamespace = jobNamespace;
        IdempotencyKey = idempotencyKey;
        JobRef = jobRef;
        JobName = jobName;
    }

    /// <summary>Which lookup field is populated.</summary>
    public JobLookupKind Kind { get; }

    /// <summary>
    /// Public job ref; populated when <see cref="Kind"/> is <see cref="JobLookupKind.JobRef"/>, and beside the id on a
    /// lookup converted from an <see cref="EnqueueJobResponse"/>, which a read that finds no job then names.
    /// </summary>
    public JobRef JobRef { get; }

    /// <summary>Database-local numeric job identity; populated when <see cref="Kind"/> is <see cref="JobLookupKind.JobId"/>.</summary>
    public long JobId { get; }

    /// <summary>
    /// Lowercase kebab-case namespace; populated when <see cref="Kind"/> is <see cref="JobLookupKind.IdempotencyKey"/> or
    /// <see cref="JobLookupKind.Permanent"/>.
    /// </summary>
    public string? JobNamespace { get; }

    /// <summary>Acta-normalized idempotency key; populated when <see cref="Kind"/> is <see cref="JobLookupKind.IdempotencyKey"/>.</summary>
    public string? IdempotencyKey { get; }

    /// <summary>The job's name, its definition's; populated when <see cref="Kind"/> is <see cref="JobLookupKind.Permanent"/>.</summary>
    public string? JobName { get; }

    /// <summary>
    /// Build a lookup by public <paramref name="jobRef"/>; the normal identity for dashboard and
    /// HTTP callers. The all-zero ref is a well-formed ref no job is minted with, so its lookup finds
    /// nothing, as an alert's or a worker's does.
    /// </summary>
    public static JobLookup ByRef(JobRef jobRef) => new(JobLookupKind.JobRef, 0, null, null, jobRef);

    /// <summary>
    /// Build a lookup by caller-supplied <paramref name="idempotencyKey"/> within
    /// <paramref name="jobNamespace"/>. Matches the root Job row only (parent_job_id IS NULL).
    /// </summary>
    public static JobLookup ByIdempotencyKey(string jobNamespace, string idempotencyKey)
    {
        jobNamespace = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace));
        idempotencyKey = KeySyntax.Canonicalize(idempotencyKey, nameof(idempotencyKey));

        return new JobLookup(JobLookupKind.IdempotencyKey, 0, jobNamespace, idempotencyKey, default);
    }

    /// <summary>
    /// Build a lookup of the permanent job of a definition that declares <see cref="ScheduledDelivery.Permanent"/>, by the
    /// definition's namespace and name: <c>jobs.RescheduleAsync(JobLookup.Permanent("shop", "nightly-sync"))</c> runs it
    /// now. A definition with no permanent job is found by none, whatever other jobs it has.
    /// </summary>
    public static JobLookup Permanent(string jobNamespace, string jobName)
    {
        jobNamespace = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace));
        jobName = NameSyntax.Canonicalize(jobName, nameof(jobName), NameSyntax.ExtendedMaxLength);

        return new JobLookup(JobLookupKind.Permanent, 0, jobNamespace, null, default, jobName);
    }

    /// <summary>
    /// Build a lookup by database-local numeric <paramref name="jobId"/>; the advanced, test, and
    /// debug path. The id is namespace-agnostic.
    /// </summary>
    public static JobLookup ById(long jobId)
    {
        return jobId <= 0
            ? throw new ArgumentOutOfRangeException(nameof(jobId), jobId, "Job id must be positive.")
            : new JobLookup(JobLookupKind.JobId, jobId, null, null, default);
    }

    public static implicit operator JobLookup(JobRef jobRef) => ByRef(jobRef);

    /// <summary>
    /// A job ref's Guid addresses its job, so a ref that travelled as a plain Guid, through a column, a message or a
    /// call that cannot carry <see cref="JobRef"/>, passes to every <see cref="IJobs"/> call as it is.
    /// </summary>
    public static implicit operator JobLookup(Guid jobRef) => ByRef(new JobRef(jobRef));

    public static implicit operator JobLookup(EnqueueJobResponse outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        // A response read back from JSON, as a step's stored result is, carries no id: its ref addresses the job.
        ArgumentOutOfRangeException.ThrowIfNegative(outcome.JobId, nameof(outcome));
        return outcome.JobId > 0 ? new JobLookup(JobLookupKind.JobId, outcome.JobId, null, null, outcome.JobRef) : ByRef(outcome.JobRef);
    }

    /// <summary>
    /// What may have happened to the job this lookup's ref named, for a read that found none, or null when the ref is
    /// not one Acta mints: a version 7 Guid, whose first 48 bits are its mint time. It names that time and the causes
    /// that fit, and is a hint, never proof: a ref can also come from a rolled-back transaction or another database.
    /// </summary>
    public string? NotFoundHint() =>
        MintedAtUtc(JobRef.Value) is { } minted
            ? $"The ref was minted at {minted.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}. If a job "
                + "held it, the job's retention may have removed it; a ref minted moments ago may belong to a "
                + "transaction that has not committed."
            : null;

    /// <summary>The message of a read that expects a job and finds none: what the lookup named, then the hint.</summary>
    internal string NoJobMessage() => NotFoundHint() is { } hint ? $"No job matches {Named()}. {hint}" : $"No job matches {Named()}.";

    /// <summary>
    /// What the lookup names, for a message: its ref when it carries one, else its id, its idempotency key or its name. The ref is
    /// printed bare, since a handler's failure message is stored and stored text holds no address.
    /// </summary>
    internal string Named() =>
        Kind == JobLookupKind.JobRef || JobRef != default ? JobRef.Bare.ToString()
        : Kind == JobLookupKind.JobId ? $"job id {JobId}"
        : Kind == JobLookupKind.IdempotencyKey ? $"idempotency key '{IdempotencyKey}' in namespace '{JobNamespace}'"
        : Kind == JobLookupKind.Permanent ? $"permanent job {JobNamespace}/{JobName}"
        : "the lookup";

    /// <summary>
    /// The mint time of a version 7 Guid, or null for any other Guid and for a time no ref Acta minted can have: before
    /// 2024, or more than a day of clock skew past now.
    /// </summary>
    private static DateTime? MintedAtUtc(Guid value)
    {
        const long floorUnixMs = 1_704_067_200_000;
        if (value.Version != 7 || (value.Variant & 0b1100) != 0b1000)
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        var unixMs = (long)(BinaryPrimitives.ReadUInt64BigEndian(bytes) >> 16);
        var ceilingUnixMs = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
        return unixMs >= floorUnixMs && unixMs <= ceilingUnixMs ? DateTime.UnixEpoch.AddMilliseconds(unixMs) : null;
    }
}
