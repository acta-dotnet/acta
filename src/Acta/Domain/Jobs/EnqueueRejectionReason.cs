namespace Acta;

/// <summary>
/// Machine-readable reason an enqueue was rejected by a namespace/tenant guard. Plain enum (not a Code
/// family): it is never persisted, so it carries no schema/snapshot footprint. Band is extensible.
/// </summary>
public enum EnqueueRejectionReason : byte
{
    /// <summary>Uninitialized rejection reason.</summary>
    Unspecified = 0,

    /// <summary>The target namespace is suspended.</summary>
    NamespaceSuspended = 1,

    /// <summary>The referenced tenant is suspended.</summary>
    TenantSuspended = 2,

    /// <summary>The referenced tenant name does not resolve.</summary>
    TenantUnknown = 3,

    /// <summary>The target namespace/job route does not resolve (the owning worker has not registered it).</summary>
    RouteUnknown = 4,

    /// <summary>The target job definition is retired and no longer accepts enqueues.</summary>
    DefinitionRetired = 5,

    /// <summary>The definition requires a tenant and the row carries none (no tenant name and no parent tenant).</summary>
    TenantRequired = 6,

    /// <summary>The definition forbids a tenant and the row names an explicit tenant name.</summary>
    TenantForbidden = 7,

    /// <summary>
    /// A child names a tenant that differs from the parent's without the explicit override opt-in, or an idempotency key
    /// is held by another tenant's job.
    /// </summary>
    TenantMismatch = 8,

    /// <summary>A child names the lane of an unfinished ancestor, so it would wait behind the ancestor that waits for it.</summary>
    AncestorLane = 9,

    /// <summary>
    /// A laned enqueue ran in a caller transaction whose isolation reads an old snapshot after the lane lock
    /// (PostgreSQL REPEATABLE READ or SERIALIZABLE, SQL Server SNAPSHOT), so it could not order the lane.
    /// </summary>
    LaneIsolation = 10,

    /// <summary>A child names a parent job that does not exist or has already finished.</summary>
    ParentUnavailable = 11,
}
