namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Semantic seeding helper over the test ORM. Provides default test values and reads back DB-assigned
/// ids; tests call seeder methods rather than building raw SQL. Writes go through the same
/// <see cref="IDbSession"/> seam as reads.
/// </summary>
internal sealed class ActaTestSeeder(IDbSession db)
{
    /// <summary>
    /// Insert a <c>namespaces</c> row and return the DB-assigned id. Defaults
    /// <paramref name="ownerTeam"/> to <c>"test"</c> when omitted; stamps the audit timestamps (these
    /// columns have no server default).
    /// </summary>
    public async Task<int> SeedJobNamespaceAsync(string name, string? ownerTeam = "test", CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return await db.From<NamespaceEntity>()
            .InsertAsync<int>(
                new NamespaceEntity
                {
                    NamespaceName = name,
                    OwnerTeam = ownerTeam,
                    Status = NamespaceStatusCode.Active,
                    CreatedAtUtc = now,
                    ModifiedAtUtc = now,
                },
                ct
            );
    }

    /// <summary>
    /// Insert a minimal <c>definitions</c> row and return the DB-assigned id. Every code-owned policy
    /// column is set to a schema-valid value so the definition integrity checks pass.
    /// <paramref name="alertProfile"/> defaults to <c>None</c>, the quiet choice for seeded rows a
    /// spec is not alerting on; the alerts specs raise it because the projector reads the profile off
    /// this join.
    /// </summary>
    public async Task<int> SeedJobDefinitionAsync(
        int namespaceId,
        string name = "test-def",
        AlertProfileCode alertProfile = AlertProfileCode.None,
        CancellationToken ct = default
    )
    {
        var now = DateTime.UtcNow;
        return await db.From<DefinitionEntity>()
            .InsertAsync<int>(
                new DefinitionEntity
                {
                    NamespaceId = namespaceId,
                    DefinitionName = name,
                    Status = DefinitionStatusCode.Active,
                    DefinitionHash = "test-hash",
                    CreatedDeploymentVersion = "test",
                    InputTypeName = "TestInput",
                    InputFormatId = 0,
                    InputFormatName = "json",
                    ResultFormatId = 0,
                    ResultFormatName = "json",
                    Priority = JobPriorityCode.Normal,
                    MaxAttempts = 1,
                    Backoff = "1m..8h",
                    ExecutionTimeoutSeconds = 30,
                    DeadlineSeconds = 0,
                    DeadlineBehavior = DeadlineBehaviorCode.Advisory,
                    JobRetentionSeconds = 3600,
                    EventRecording = EventRecordingCode.Failures,
                    AlertProfile = alertProfile,
                    TenantRequirement = TenantRequirementCode.Optional,
                    CreatedAtUtc = now,
                    ModifiedAtUtc = now,
                    Manifest = DurableNameManifest.AllUnknown,
                },
                ct
            );
    }

    /// <summary>
    /// Insert a <c>jobs</c> row (satisfying the namespace/definition FKs, and the tenant FK when
    /// <paramref name="tenantId"/> is supplied) and return its DB-assigned id plus the generated public
    /// <c>job_ref</c>. Seeds a definition first when one is not supplied.
    /// </summary>
    public async Task<(long JobId, Guid JobRef)> SeedJobAsync(
        int namespaceId,
        int? definitionId = null,
        int? tenantId = null,
        CancellationToken ct = default
    )
    {
        var defId = definitionId ?? await SeedJobDefinitionAsync(namespaceId, ct: ct);
        var jobRef = Guid.NewGuid();
        var jobId = await db.From<JobEntity>()
            .InsertAsync<long>(
                new JobEntity
                {
                    JobRef = jobRef,
                    NamespaceId = namespaceId,
                    DefinitionId = defId,
                    TenantId = tenantId,
                    // Non-zero format + non-null input satisfies ck_jobs_input_pair (and avoids a
                    // null varbinary parameter, which SQL Server cannot implicitly type).
                    InputFormatId = 1,
                    Input = [0],
                    EventRecording = EventRecordingCode.Failures,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                ct
            );
        return (jobId, jobRef);
    }
}
