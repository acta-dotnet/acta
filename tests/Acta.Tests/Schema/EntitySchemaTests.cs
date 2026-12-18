using System.Reflection;
using Xunit;

namespace Acta.Tests.Schema;

/// <summary>
/// Unit tests for the schema-aware <see cref="DbEntitySpec"/> + <see cref="ActaSchema"/> layer that
/// the provider operations, the migration emitters, and future drift checks all bind through. The
/// entity model is the source of truth - if these break, the guarantee that the schema descriptor
/// stays aligned with the entity model is broken.
/// </summary>
public class EntitySchemaTests
{
    [Fact]
    public void JobSchema_Has_AllExpectedColumns()
    {
        var s = ActaEntitySchema.For<JobEntity>();

        Assert.Equal("jobs", s.TableName);
        Assert.Equal("pk_jobs", s.PrimaryKey.Name);
        Assert.Equal(["job_id"], s.PrimaryKey.Columns);
        Assert.Contains(s.Columns, c => c.Name == "job_ref");
        Assert.Contains(s.Columns, c => c.Name == "idempotency_key");
        Assert.Contains(s.Columns, c => c.Name == "input");
        Assert.Contains(s.Columns, c => c.Name == "parent_job_id");
        Assert.Contains(s.Columns, c => c.Name == "lineage_root_job_id");
        Assert.Equal("event-recording", s.Column("event_recording_code").CodeKind);
    }

    [Fact]
    public void Catalog_And_Satellite_Tables_Name_Their_Own_Identity_And_Columns()
    {
        Assert.Equal(["definition_id"], ActaEntitySchema.For<DefinitionEntity>().PrimaryKey.Columns);
        Assert.Equal(["lane_id"], ActaEntitySchema.For<LaneEntity>().PrimaryKey.Columns);
        Assert.Equal(["namespace_id"], ActaEntitySchema.For<NamespaceEntity>().PrimaryKey.Columns);
        Assert.Equal(["tenant_id"], ActaEntitySchema.For<TenantEntity>().PrimaryKey.Columns);
        Assert.Equal(["worker_id"], ActaEntitySchema.For<WorkerEntity>().PrimaryKey.Columns);
        Assert.Equal(["alert_id"], ActaEntitySchema.For<AlertEntity>().PrimaryKey.Columns);
        Assert.Equal(["job_id", "step_name"], ActaEntitySchema.For<StepEntity>().PrimaryKey.Columns);
        Assert.Equal(["job_id", "checkpoint_kind_code", "checkpoint_name"], ActaEntitySchema.For<CheckpointEntity>().PrimaryKey.Columns);

        var definition = ActaEntitySchema.For<DefinitionEntity>();
        Assert.Equal("COALESCE(job_priority_code_override, job_priority_code)", definition.Column("job_priority_code_effective").Generated);
        Assert.Equal(
            "COALESCE(event_recording_code_override, event_recording_code)",
            definition.Column("event_recording_code_effective").Generated
        );
        Assert.True(definition.Column("lane_name").IsNullable);

        var worker = ActaEntitySchema.For<WorkerEntity>();
        Assert.Contains(worker.Columns, c => c.Name == "host_name");
        Assert.Contains(worker.Checks, c => c.Name == "ck_workers_max_concurrent_executors" && c.Sql == "max_concurrent_executors > 0");

        Assert.Equal("step-status", ActaEntitySchema.For<StepEntity>().Column("step_status_code").CodeKind);

        var alertColumns = ActaEntitySchema.For<AlertEntity>().Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Superset(new HashSet<string> { "alert_severity_code", "alert_kind_code", "alert_message" }, alertColumns);
    }

    [Fact]
    public void JobStateSchema_Owns_MutableState()
    {
        var s = ActaEntitySchema.For<JobStateEntity>();

        Assert.Equal("jobs_state", s.TableName);
        Assert.Equal("pk_jobs_state", s.PrimaryKey.Name);
        Assert.Equal(["job_id"], s.PrimaryKey.Columns);
        Assert.Contains(s.Columns, c => c.Name == "job_status_code");
        Assert.Contains(s.Columns, c => c.Name == "job_priority_code");
        Assert.Contains(s.Columns, c => c.Name == "version");
    }

    [Fact]
    public void ScheduleSchema_Does_Not_Carry_ActorColumns()
    {
        var columns = ActaEntitySchema.For<ScheduleEntity>().Columns.Select(static c => c.Name).ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("actor_code", columns);
        Assert.DoesNotContain("actor", columns);
    }

    [Fact]
    public void ScheduleSchema_Leaves_The_Cursor_To_Its_State_Row()
    {
        var config = ActaEntitySchema.For<ScheduleEntity>();
        var state = ActaEntitySchema.For<ScheduleStateEntity>();

        Assert.Equal(["schedule_id"], config.PrimaryKey.Columns);
        Assert.Equal("schedules_state", state.TableName);
        Assert.Equal("pk_schedules_state", state.PrimaryKey.Name);
        Assert.Equal(["schedule_id"], state.PrimaryKey.Columns);
        Assert.DoesNotContain(config.Columns, c => c.Name.Contains("occurrence", StringComparison.Ordinal));
        Assert.Equal(
            [
                "schedule_id",
                "namespace_id",
                "next_occurrence_at_utc",
                "next_evaluation_at_utc",
                "evaluation_status_code",
                "outstanding_count",
                "modified_at_utc",
                "version",
            ],
            state.Columns.Select(c => c.Name)
        );

        var index = Assert.Single(state.Indexes, i => i.Name == "ix_schedules_state_namespace_next");
        Assert.Equal(["namespace_id", "next_occurrence_at_utc", "schedule_id"], index.Columns);
        Assert.Equal("next_occurrence_at_utc IS NOT NULL", index.Filter);
        var due = Assert.Single(state.Indexes, i => i.Name == "ix_schedules_state_due");
        Assert.Equal(["namespace_id", "next_evaluation_at_utc", "schedule_id"], due.Columns);
        Assert.Equal("next_evaluation_at_utc IS NOT NULL", due.Filter);
    }

    [Fact]
    public void Job_ClrType_Is_Set()
    {
        Assert.Equal(typeof(JobEntity), ActaEntitySchema.For<JobEntity>().ClrType);
    }

    [Fact]
    public void StatusCode_Is_ByteBackedCode()
    {
        var c = ActaEntitySchema.For<JobStateEntity>().Column("job_status_code");

        Assert.Equal(DbKind.Byte, c.Kind);
        Assert.True(c.IsCoded);
        Assert.False(c.IsNullable);
    }

    [Fact]
    public void PriorityCode_Is_ByteBackedCode()
    {
        var c = ActaEntitySchema.For<JobStateEntity>().Column("job_priority_code");

        Assert.Equal(DbKind.Byte, c.Kind);
        Assert.True(c.IsCoded);
    }

    [Fact]
    public void EventMessage_Is_NullableUnicode512()
    {
        var c = ActaEntitySchema.For<EventEntity>().Column("event_message");

        Assert.Equal(DbKind.UnicodeString, c.Kind);
        Assert.Equal(512, c.Size);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void IdempotencyKey_Is_NullableUnicode128()
    {
        var c = ActaEntitySchema.For<JobEntity>().Column("idempotency_key");

        Assert.Equal(DbKind.UnicodeString, c.Kind);
        Assert.Equal(128, c.Size);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void CaseExact_Marks_Names_And_Compared_Keys()
    {
        // A name is ASCII and folded on input, and a database collation may still call two different names equal. A
        // deployment version is an application's own text, compared to decide whether a build has deployed, and every
        // copy of it compares the same way. The actor is display text, never compared, so it is not here.
        var caseExact = ActaEntitySchema
            .Entities.SelectMany(e => e.Columns.Where(c => c.CaseExact).Select(c => $"{e.TableName}.{c.Name}"))
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            [
                "alerts.channel_name",
                "alerts.deduplication_key",
                "calendars.calendar_name",
                "checkpoints.checkpoint_name",
                "definitions.alert_channel_name",
                "definitions.alert_channel_name_effective",
                "definitions.alert_channel_name_override",
                "definitions.created_deployment_version",
                "definitions.definition_name",
                "definitions.lane_name",
                "definitions.rate_name",
                "deployments.deployment_version",
                "jobs.concurrency_key",
                "jobs.correlation_key",
                "jobs.idempotency_key",
                "lanes.lane_name",
                "ledgers.ledger_name",
                "locks.lock_key",
                "namespaces.deployment_version",
                "namespaces.namespace_name",
                "schedules.availability_calendar_name",
                "schedules.expression",
                "schedules.schedule_name",
                "sequences.sequence_name",
                "steps.step_name",
                "tags.tag_name",
                "tags.tag_value_search",
                "tenants.tenant_name",
                "workers.deployment_version",
            ],
            caseExact
        );
    }

    [Fact]
    public void Input_Is_NullablePayload()
    {
        var c = ActaEntitySchema.For<JobEntity>().Column("input");

        Assert.Equal(DbKind.BinaryPayload, c.Kind);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void EventCode_Is_ByteBackedCode()
    {
        var c = ActaEntitySchema.For<EventEntity>().Column("event_code");

        Assert.Equal(DbKind.Byte, c.Kind);
        Assert.True(c.IsCoded);
    }

    [Fact]
    public void JobState_Version_Is_ConcurrencyToken()
    {
        var c = ActaEntitySchema.For<JobStateEntity>().Column("version");

        Assert.True(c.IsConcurrencyToken);
        Assert.Equal(DbKind.Int64, c.Kind);
    }

    [Fact]
    public void Job_Id_Is_DbAssignedIdentity()
    {
        // Job.Id is a single-column integer PK with no Manual=true, so it triggers the IDENTITY
        // emission convention (provider-native identity assigns the id at INSERT).
        var c = ActaEntitySchema.For<JobEntity>().Column("job_id");

        Assert.True(c.IsPrimaryKey);
        Assert.True(c.IsIdentity);
    }

    [Fact]
    public void JobNamespace_Id_Is_DbAssignedIdentity()
    {
        // JobNamespace.Id is another "not manual" single-column integer PK that triggers the
        // IDENTITY emission convention.
        var c = ActaEntitySchema.For<NamespaceEntity>().Column("namespace_id");

        Assert.True(c.IsIdentity);
    }

    [Fact]
    public void JobState_JobId_Is_ManualKey()
    {
        // Manual = true: the enqueue writes the job's id, so no identity is emitted.
        var c = ActaEntitySchema.For<JobStateEntity>().Column("job_id");

        Assert.True(c.IsPrimaryKey);
        Assert.False(c.IsIdentity);
    }

    [Fact]
    public void JobEvent_Key_Is_NamespaceCreatedThenGlobalIdentity()
    {
        // PostgreSQL keys events by (namespace_id, created_at_utc, event_id), SQL Server clusters by
        // (worker_id, namespace_id, created_at_utc, event_id) for disjoint per-worker insert tails, and both include
        // created_at_utc for declarative time-range partitioning. event_id keeps the one global identity, worker_id
        // stays a default-0 column, and ix_events_namespace_created is omitted only where the PK already leads with its
        // columns (PG).
        var s = ActaEntitySchema.For<EventEntity>();

        Assert.Equal("pk_events", s.PrimaryKey.Name);
        Assert.Equal(["namespace_id", "created_at_utc", "event_id"], s.PrimaryKey.Columns);
        Assert.Equal(["worker_id", "namespace_id", "created_at_utc", "event_id"], s.PrimaryKey.SqlServerColumns);
        Assert.Equal("event_id", s.PrimaryKey.Identity);
        Assert.True(s.Column("event_id").IsIdentity);
        Assert.True(s.Column("namespace_id").IsPrimaryKey);
        Assert.True(s.Column("created_at_utc").IsPrimaryKey);

        var worker = s.Column("worker_id");
        Assert.False(worker.IsPrimaryKey);
        Assert.False(worker.IsIdentity);
        Assert.False(worker.IsNullable);
        Assert.Equal(DbDefault.Zero, worker.Default);

        var nsCreated = Assert.Single(s.Indexes, i => i.Name == "ix_events_namespace_created");
        Assert.True(nsCreated.OmitWhenPrimaryKeyLeads);
    }

    [Fact]
    public void JobEvent_CreatedAtUtc_Has_UtcNowDefault()
    {
        var c = ActaEntitySchema.For<EventEntity>().Column("created_at_utc");

        Assert.Equal(DbDefault.UtcNow, c.Default);
        Assert.True(c.HasServerDefault);
    }

    [Fact]
    public void Job_CreatedAtUtc_Has_UtcNowDefault()
    {
        var c = ActaEntitySchema.For<JobEntity>().Column("created_at_utc");

        Assert.Equal(DbDefault.UtcNow, c.Default);
        Assert.True(c.HasServerDefault);
    }

    [Fact]
    public void Schedule_TimeZoneId_Has_No_ServerDefault()
    {
        // The registration routine always supplies time_zone_id (defaulting to 'UTC' in code), so the
        // column carries no server DEFAULT: the value is caller-owned, not DB-owned.
        var c = ActaEntitySchema.For<ScheduleEntity>().Column("time_zone_id");

        Assert.Equal(DbDefault.None, c.Default);
        Assert.False(c.HasServerDefault);
    }

    [Fact]
    public void JobState_Indexes_Include_Ready()
    {
        var ix = ActaEntitySchema.For<JobStateEntity>().Indexes;

        Assert.Contains(ix, i => i.Name == "ix_jobs_state_claim_ready" && !i.IsUnique);
    }

    [Fact]
    public void Job_Checks_Include_InputPair()
    {
        var ck = ActaEntitySchema.For<JobEntity>().Checks;

        Assert.Contains(ck, c => c.Name == "ck_jobs_input_pair");
    }

    [Fact]
    public void JobEvent_Has_NoForeignKeys()
    {
        // Audit table: retention runs independently of references.
        Assert.Empty(ActaEntitySchema.For<EventEntity>().ForeignKeys);
    }

    [Fact]
    public void StatusCode_Captures_EnumTypeName()
    {
        var c = ActaEntitySchema.For<JobStateEntity>().Column("job_status_code");
        Assert.Equal("JobStatus", c.EnumTypeName);
    }

    [Fact]
    public void StatusCode_Captures_CodeKind_FromGeneratedCompanion()
    {
        // The source generator emits CodeManifestEntry instances on each [Code] enum's
        // companion class; DbEntitySpec reads the kebab CodeKind off the first entry.
        // If this assertion breaks, the generator's emission shape changed.
        var c = ActaEntitySchema.For<JobStateEntity>().Column("job_status_code");
        Assert.NotNull(c.CodeKind);
        Assert.False(string.IsNullOrEmpty(c.CodeKind));
    }

    [Fact]
    public void Column_Lookup_Is_CaseSensitive()
    {
        var s = ActaEntitySchema.For<JobStateEntity>();
        Assert.Throws<InvalidOperationException>(() => s.Column("Job_Status_Code"));
        Assert.Throws<InvalidOperationException>(() => s.Column("JOB_STATUS_CODE"));
    }

    [Fact]
    public void Column_Lookup_Throws_OnMissing()
    {
        var s = ActaEntitySchema.For<JobEntity>();
        Assert.Throws<InvalidOperationException>(() => s.Column("does_not_exist"));
    }

    [Fact]
    public void ActaSchema_Surfaces_Same_Column_Instances()
    {
        var byActa = ActaEntitySchema.JobState.JobStatusCode;
        var bySchema = ActaEntitySchema.For<JobStateEntity>().Column("job_status_code");

        Assert.Equal(bySchema, byActa.Untyped);
    }

    [Fact]
    public void ActaSchema_JobEvent_Table_Name()
    {
        Assert.Equal("events", ActaEntitySchema.Event.Entity.TableName);
    }

    [Fact]
    public void Entities_Manifest_Covers_AllKnownEntities()
    {
        var names = ActaEntitySchema.Entities.Select(e => e.TableName).ToList();

        // Spot-check several entities from each category.
        Assert.Contains("jobs", names);
        Assert.Contains("events", names);
        Assert.Contains("definitions", names);
        Assert.Contains("namespaces", names);
        Assert.Contains("jobs_state", names);
        Assert.Contains("schedules_state", names);
        Assert.Contains("workers", names);
    }

    [Fact]
    public void JobTenant_Catalog_Has_TenantName_Unique_And_StatusCode()
    {
        var s = ActaEntitySchema.For<TenantEntity>();

        Assert.Equal("tenants", s.TableName);
        Assert.Equal("pk_tenants", s.PrimaryKey.Name);
        Assert.Contains(s.Indexes, i => i.Name == "ux_tenants_name" && i.IsUnique && i.Columns.SequenceEqual(["tenant_name"]));

        var key = s.Column("tenant_name");
        Assert.Equal(DbKind.AsciiString, key.Kind);
        Assert.Equal(128, key.Size);
        Assert.False(key.IsNullable);

        var status = s.Column("tenant_status_code");
        Assert.True(status.IsCoded);
        Assert.False(status.IsNullable);
    }

    [Fact]
    public void JobTenant_Id_Is_DbAssignedIdentity()
    {
        var c = ActaEntitySchema.For<TenantEntity>().Column("tenant_id");

        Assert.True(c.IsIdentity);
        Assert.Equal(DbKind.Int32, c.Kind);
    }

    [Fact]
    public void Job_TenantId_Is_NullableInt()
    {
        var c = ActaEntitySchema.For<JobEntity>().Column("tenant_id");

        Assert.Equal(DbKind.Int32, c.Kind);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void JobEvent_TenantId_Is_NullableInt()
    {
        var c = ActaEntitySchema.For<EventEntity>().Column("tenant_id");

        Assert.Equal(DbKind.Int32, c.Kind);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void Entities_Manifest_Includes_JobTenant()
    {
        Assert.Contains("tenants", ActaEntitySchema.Entities.Select(e => e.TableName));
    }

    [Fact]
    public void Tenant_Status_Immediately_Follows_TenantName_In_Column_Order()
    {
        var columns = ActaEntitySchema.For<TenantEntity>().Columns.Select(c => c.Name).ToList();

        Assert.Equal(["tenant_id", "tenant_name", "tenant_status_code"], columns.Take(3));
    }

    [Fact]
    public void Definition_DisplayName_Triplet_Follows_RunbookUrl_Pattern()
    {
        var s = ActaEntitySchema.For<DefinitionEntity>();
        var bare = s.Column("display_name");
        Assert.Equal(DbKind.UnicodeString, bare.Kind);
        Assert.Equal(128, bare.Size);
        Assert.True(bare.IsNullable);
        Assert.True(s.Column("display_name_override").IsNullable);
        Assert.Equal("COALESCE(display_name_override, display_name)", s.Column("display_name_effective").Generated);
        var desc = s.Column("description");
        Assert.Equal(512, desc.Size);
        Assert.Equal("COALESCE(description_override, description)", s.Column("description_effective").Generated);
    }

    [Fact]
    public void Definition_Backoff_Triplet_Is_UnicodeString64()
    {
        var s = ActaEntitySchema.For<DefinitionEntity>();
        var bare = s.Column("backoff");
        Assert.Equal(DbKind.UnicodeString, bare.Kind);
        Assert.Equal(64, bare.Size);
        Assert.False(bare.IsNullable);
        Assert.True(s.Column("backoff_override").IsNullable);
        Assert.Equal("COALESCE(backoff_override, backoff)", s.Column("backoff_effective").Generated);
    }

    [Fact]
    public void Schedule_Description_Is_NullableUnicode512()
    {
        var c = ActaEntitySchema.For<ScheduleEntity>().Column("description");
        Assert.Equal(DbKind.UnicodeString, c.Kind);
        Assert.Equal(512, c.Size);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void Tenant_DisplayName_Is_NullableUnicode128()
    {
        var c = ActaEntitySchema.For<TenantEntity>().Column("display_name");
        Assert.Equal(DbKind.UnicodeString, c.Kind);
        Assert.Equal(128, c.Size);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void Alert_AcknowledgedAt_Is_NullableInstant()
    {
        var c = ActaEntitySchema.For<AlertEntity>().Column("acknowledged_at_utc");
        Assert.Equal(DbKind.UtcInstant, c.Kind);
        Assert.True(c.IsNullable);
    }

    [Fact]
    public void Namespace_StatusCode_Is_ByteBackedCode()
    {
        var c = ActaEntitySchema.For<NamespaceEntity>().Column("namespace_status_code");
        Assert.Equal(DbKind.Byte, c.Kind);
        Assert.True(c.IsCoded);
        Assert.False(c.IsNullable);
    }

    [Fact]
    public void Constraint_And_Index_Names_Are_Unique_Across_The_Schema()
    {
        var duplicates = ActaEntitySchema
            .Entities.SelectMany(e =>
                e.Checks.Select(c => c.Name)
                    .Concat(e.Indexes.Select(i => i.Name))
                    .Concat(e.ForeignKeys.Select(f => f.Name))
                    .Append(e.PrimaryKey.Name)
            )
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToArray();

        Assert.Empty(duplicates);
    }

    [Fact]
    public void Constraint_And_Index_Names_Follow_Table_Prefix_Convention()
    {
        var violations = new List<string>();
        foreach (var entity in ActaEntitySchema.Entities)
        {
            var table = entity.TableName;
            if (entity.PrimaryKey.Name != $"pk_{table}")
            {
                violations.Add($"{table}: PK '{entity.PrimaryKey.Name}' should be 'pk_{table}'");
            }

            foreach (var index in entity.Indexes)
            {
                var expectedPrefix = index.IsUnique ? $"ux_{table}_" : $"ix_{table}_";
                if (!index.Name.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    violations.Add($"{table}: index '{index.Name}' (unique={index.IsUnique}) must start with '{expectedPrefix}'");
                }
            }

            foreach (var check in entity.Checks)
            {
                if (!check.Name.StartsWith($"ck_{table}_", StringComparison.Ordinal))
                {
                    violations.Add($"{table}: check '{check.Name}' must start with 'ck_{table}_'");
                }
            }

            foreach (var fk in entity.ForeignKeys)
            {
                if (!fk.Name.StartsWith($"fk_{table}_", StringComparison.Ordinal))
                {
                    violations.Add($"{table}: foreign key '{fk.Name}' must start with 'fk_{table}_'");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Audit_And_Concurrency_Columns_Sit_At_The_Entity_Tail_In_Canonical_Order()
    {
        // Structural exceptions: events.created_at_utc is a composite PK key column; calendars.published_at_utc sits
        // between created_at_utc and modified_at_utc while calendars.version is a semantic revision (not a concurrency
        // token); jobs_state keeps result_format_id/result between modified_at_utc and its trailing version token.
        var allowed = new HashSet<string>(["events", "calendars", "jobs_state"], StringComparer.Ordinal);
        string[] canonical = ["created_at_utc", "modified_at_utc", "version"];
        var violations = new List<string>();

        foreach (var entity in ActaEntitySchema.Entities)
        {
            if (allowed.Contains(entity.TableName))
            {
                continue;
            }

            var columns = entity.Columns.Select(static c => c.Name).ToList();
            var audit = entity
                .Columns.Where(static c => c.Name is "created_at_utc" or "modified_at_utc" || c.IsConcurrencyToken)
                .Select(static c => c.Name)
                .ToList();
            if (audit.Count == 0)
            {
                continue;
            }

            var expectedOrder = canonical.Where(audit.Contains).ToList();
            if (!audit.SequenceEqual(expectedOrder, StringComparer.Ordinal))
            {
                violations.Add(
                    $"{entity.TableName}: audit order [{string.Join(", ", audit)}] should be [{string.Join(", ", expectedOrder)}]"
                );
            }

            var tail = columns.Skip(columns.Count - audit.Count).ToList();
            if (!tail.SequenceEqual(expectedOrder, StringComparer.Ordinal))
            {
                violations.Add(
                    $"{entity.TableName}: trailing columns [{string.Join(", ", tail)}] must be [{string.Join(", ", expectedOrder)}]"
                );
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Runtime_ActaSchema_Matches_ActaEntitySchema()
    {
        Assert.Equal(ActaEntitySchema.Entities.Select(static e => e.TableName), ActaSchema.TableNames);

        var expectedStorage = ActaEntitySchema
            .Entities.Where(static e => e.FillFactor > 0 || e.AggressiveAutovacuum)
            .Select(static e => (e.TableName, e.FillFactor, e.AggressiveAutovacuum))
            .ToArray();
        var actualStorage = ActaSchema
            .PostgresStorageTables.Select(static s => (s.TableName, s.FillFactor, s.AggressiveAutovacuum))
            .ToArray();
        Assert.Equal(expectedStorage, actualStorage);

        var runtimeSchemaType = typeof(ActaSchema);
        var modelSchemaType = typeof(ActaEntitySchema);
        foreach (var entity in ActaEntitySchema.Entities)
        {
            var accessorName = entity.ClrType.Name.EndsWith("Entity", StringComparison.Ordinal)
                ? entity.ClrType.Name[..^"Entity".Length]
                : entity.ClrType.Name;

            var runtimeTable = runtimeSchemaType.GetNestedType(accessorName, BindingFlags.Public);
            Assert.NotNull(runtimeTable);

            var modelTableProp = modelSchemaType.GetProperty(accessorName, BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(modelTableProp);
            var modelTableInstance = modelTableProp.GetValue(null)!;
            var modelTableType = modelTableInstance.GetType();

            var runtimeFields = runtimeTable
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .ToDictionary(static f => f.Name, StringComparer.Ordinal);
            var modelColumnProps = modelTableType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static p => p.Name != "Entity")
                .ToDictionary(static p => p.Name, StringComparer.Ordinal);

            Assert.Equal(modelColumnProps.Count, runtimeFields.Count);
            foreach (var (colAccessor, modelProp) in modelColumnProps)
            {
                Assert.True(runtimeFields.TryGetValue(colAccessor, out var runtimeField), $"Missing {accessorName}.{colAccessor}");
                Assert.Equal(modelProp.PropertyType.GetGenericArguments()[0], runtimeField.FieldType.GetGenericArguments()[0]);

                var expectedSpec = modelProp.GetValue(modelTableInstance)!;
                var actualSpec = runtimeField.GetValue(null)!;

                Assert.Equal(
                    modelProp.PropertyType.GetProperty("ParameterName")!.GetValue(expectedSpec),
                    runtimeField.FieldType.GetField("ParameterName")!.GetValue(actualSpec)
                );
                Assert.Equal(
                    modelProp.PropertyType.GetProperty("Kind")!.GetValue(expectedSpec),
                    runtimeField.FieldType.GetField("Kind")!.GetValue(actualSpec)
                );
                Assert.Equal(
                    modelProp.PropertyType.GetProperty("Size")!.GetValue(expectedSpec),
                    runtimeField.FieldType.GetField("Size")!.GetValue(actualSpec)
                );
            }
        }
    }
}
