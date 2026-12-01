namespace Acta;

internal static class JobEnqueueRequestValidation
{
    public static EnqueueJobRequest NormalizeAndValidate(EnqueueJobRequest request, string paramName)
    {
        ArgumentNullException.ThrowIfNull(request, paramName);

        ValidateSchedule(request, paramName);
        ValidateParentId(request, paramName);
        ValidatePriority(request, paramName);

        return request with
        {
            JobNamespace = NameSyntax.Canonicalize(
                request.JobNamespace,
                Field(paramName, nameof(EnqueueJobRequest.JobNamespace)),
                reserveSystem: true
            ),
            JobName = NameSyntax.Canonicalize(
                request.JobName,
                Field(paramName, nameof(EnqueueJobRequest.JobName)),
                NameSyntax.ExtendedMaxLength,
                reserveSystem: true
            ),
            IdempotencyKey = request.IdempotencyKey is null
                ? null
                : IdempotencyKey.Canonicalize(request.IdempotencyKey, Field(paramName, nameof(EnqueueJobRequest.IdempotencyKey))),
            CorrelationKey = request.CorrelationKey is null
                ? null
                : KeySyntax.Canonicalize(
                    request.CorrelationKey,
                    Field(paramName, nameof(EnqueueJobRequest.CorrelationKey)),
                    NameSyntax.DefaultMaxLength
                ),
            ConcurrencyKey = request.ConcurrencyKey is null
                ? null
                : KeySyntax.Canonicalize(request.ConcurrencyKey, Field(paramName, nameof(EnqueueJobRequest.ConcurrencyKey))),
            Lane = request.Lane is null ? null : CanonicalizeName(request.Lane, Field(paramName, nameof(EnqueueJobRequest.Lane))),
            TenantName = request.TenantName is null
                ? null
                : CanonicalizeName(request.TenantName, Field(paramName, nameof(EnqueueJobRequest.TenantName))),
            Tags = NormalizeTags(request.Tags, paramName),
        };
    }

    private static string CanonicalizeName(string value, string paramName) =>
        NameSyntax.Canonicalize(value, paramName, NameSyntax.ExtendedMaxLength, reserveSystem: true);

    private static TagInput[]? NormalizeTags(IReadOnlyList<TagInput>? tags, string paramName) =>
        tags is null ? null : TagInput.NormalizeSet(tags, Field(paramName, nameof(EnqueueJobRequest.Tags)), "job");

    /// <summary>
    /// The absolute instant and the relative delay exclude each other, because the enqueue SQL's COALESCE would
    /// silently prefer the absolute one.
    /// </summary>
    private static void ValidateSchedule(EnqueueJobRequest request, string paramName)
    {
        if (request.NextRunAtUtc is not null && request.DelaySeconds is not null)
        {
            throw new ArgumentException("Use NextRunAtUtc or DelaySeconds, not both.", paramName);
        }

        if (request.DelaySeconds is < 0)
        {
            throw new ArgumentOutOfRangeException(
                Field(paramName, nameof(EnqueueJobRequest.DelaySeconds)),
                request.DelaySeconds,
                "DelaySeconds must be non-negative."
            );
        }
    }

    private static void ValidateParentId(EnqueueJobRequest request, string paramName)
    {
        if (request.ParentJobId is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                Field(paramName, nameof(EnqueueJobRequest.ParentJobId)),
                request.ParentJobId,
                "ParentJobId must be positive."
            );
        }

        // The override is a cross-tenant CHILD opt-in: without a parent there is no tenant to cross,
        // and without an explicit key there is nothing to override with.
        if (request.OverrideParentTenant && (request.ParentJobId is null || request.TenantName is null))
        {
            throw new ArgumentException(
                "OverrideParentTenant requires both a ParentJobId and an explicit TenantName.",
                Field(paramName, nameof(EnqueueJobRequest.OverrideParentTenant))
            );
        }
    }

    private static void ValidatePriority(EnqueueJobRequest request, string paramName)
    {
        if (request.Priority is { } priority && (priority == JobPriorityCode.Unspecified || !Enum.IsDefined(priority)))
        {
            throw new ArgumentOutOfRangeException(
                Field(paramName, nameof(EnqueueJobRequest.Priority)),
                priority,
                "Priority is not a priority band."
            );
        }
    }

    private static string Field(string paramName, string memberName) => $"{paramName}.{memberName}";
}
