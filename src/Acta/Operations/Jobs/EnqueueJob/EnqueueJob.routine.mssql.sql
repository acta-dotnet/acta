/* Only the namespace name and the job name are required; the other parameters default (the job ref is
   server-generated when omitted; the input format defaults json/none by input presence). */
/* The tag TVP has no default (SQL Server TVPs cannot); pass an empty table variable for a tag-free enqueue. */
CREATE OR ALTER PROCEDURE {{schema}}.enqueue_job
    @p_job_ref UNIQUEIDENTIFIER = NULL,
    @p_namespace_name VARCHAR(128) = NULL,
    @p_job_name VARCHAR(128) = NULL,
    @p_idempotency_key NVARCHAR(128) = NULL,
    @p_correlation_key NVARCHAR(128) = NULL,
    @p_job_priority_code_override TINYINT = NULL,
    @p_input_format_id TINYINT = NULL,
    @p_input VARBINARY(MAX) = NULL,
    @p_concurrency_key NVARCHAR(128) = NULL,
    @p_next_run_at_utc DATETIME2(3) = NULL,
    @p_delay_seconds INT = NULL,
    @p_parent_job_id BIGINT = NULL,
    @p_tenant_name VARCHAR(128) = NULL,
    @p_tenant_override BIT = 0,
    @p_tags {{schema}}.enqueue_tags READONLY,
    @p_lane_name VARCHAR(128) = NULL,
    @p_parent_execution_number BIGINT = NULL,
    @p_parent_worker_id INT = NULL,
    @p_has_tags BIT = 1
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @ns_id INT, @ns_status TINYINT, @def_id INT, @def_priority SMALLINT;
        DECLARE @def_event_recording TINYINT, @def_status TINYINT, @def_tenant_req TINYINT;
        DECLARE @tenant_id INT, @tenant_status TINYINT, @lineage BIGINT, @parent_corr NVARCHAR(128), @parent_tenant INT;
        DECLARE @existing_id BIGINT, @existing_ref UNIQUEIDENTIFIER, @existing_tenant INT, @job_id BIGINT;
        DECLARE @lane VARCHAR(128), @lane_id BIGINT, @lane_position BIGINT, @ancestor_lane_hits INT;

        -- SQL Server owns a local transaction only when invoked outside one. Inside a caller's transaction (direct
        -- transactional enqueue) the entry count is > 0: run the work but neither commit nor roll back it; on error
        -- rethrow and let the caller roll back the whole transaction.

        -- Server-generate the job ref when the caller omits it (a proc default cannot be NEWID()).
        SET @p_job_ref = COALESCE(@p_job_ref, NEWID());

        -- The claim reads band by band, so a priority between two bands would be stored and never claimed.
        IF @p_job_priority_code_override NOT IN (10 /* JobPriority.Bulk */, 50 /* JobPriority.Normal */, 70 /* JobPriority.High */, 90 /* JobPriority.Critical */, 100 /* JobPriority.Realtime */)
            THROW 50014, 'Enqueue rejected: the job priority is not a priority band (10, 50, 70, 90, 100).', 1;

        /* A blank key is a key: every later enqueue with it would deduplicate onto the first job, or share its slot. */
        /* SQL Server compares strings padded, so a key of spaces is refused with the empty one, as PostgreSQL's trim
           does. */
        IF @p_idempotency_key = '' OR @p_correlation_key = '' OR @p_concurrency_key = ''
            THROW 50015, 'Enqueue rejected: a key is blank. Pass NULL for no key.', 1;

        SELECT
            @ns_id = ns.namespace_id,
            @ns_status = ns.namespace_status_code,
            @def_id = jd.definition_id,
            @def_priority = jd.job_priority_code_effective,
            @def_event_recording = jd.event_recording_code_effective,
            @def_status = jd.definition_status_code,
            @def_tenant_req = jd.tenant_requirement_code,
            @lane = COALESCE(@p_lane_name, jd.lane_name)
        -- Seeks its own namespace and definition: a caller's transaction at repeatable read or serializable keeps every
        -- row a read touches locked to commit, so a scan would hold every namespace's row (docs/sql-internals.md,
        -- "Locking reads seek").
        FROM {{schema}}.namespaces ns WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
            ON
                jd.namespace_id = ns.namespace_id
                AND jd.definition_name = @p_job_name
        WHERE ns.namespace_name = @p_namespace_name;

        IF @def_id IS NULL
            BEGIN
                DECLARE
                    @route_msg NVARCHAR(2048) = 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown'
                    + ' namespace or job. Have the jobs been deployed there (jobs deploy)?';
                THROW 50001, @route_msg, 1;
            END;

        -- A suspended namespace refuses new roots only: a child is the work of a parent already admitted.
        IF @ns_status <> 10 /* NamespaceStatus.Active */ AND @p_parent_job_id IS NULL
            BEGIN
                THROW 50005, 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.', 1;
            END;

        IF @def_status <> 10 /* DefinitionStatus.Active */
            BEGIN
                THROW 50003, 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.', 1;
            END;

        /* The lane has one mutex, held to the commit against every settle and enqueue in it, so Ready versus Blocked
           below is decided on a stable member set. */
        /* On SQL Server the lane row is that mutex (docs/sql-internals.md, "Lane lock order"). The name only resolves
           the id; the update that takes the job's position locks the row by id, on the clustered key. */
        /* Ready versus Blocked is read after the lane lock, which only a per-statement snapshot sees. */
        /* On SQL Server a SNAPSHOT transaction (level 5) never sees it. */
        IF @lane IS NOT NULL
            AND (SELECT s.transaction_isolation_level FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID) = 5
            THROW 50011, 'ACTA:ENQ_LANE_ISOLATION:Enqueue rejected: a laned enqueue cannot run in a SNAPSHOT caller transaction.', 1;

        DECLARE @lane_found BIGINT;
        WHILE @lane IS NOT NULL AND @lane_id IS NULL
            BEGIN
                SET @lane_found = NULL;
                SELECT @lane_found = l.lane_id
                FROM {{schema}}.lanes l
                WHERE
                    l.namespace_id = @ns_id
                    AND l.lane_name = @lane;

                IF @lane_found IS NOT NULL
                    UPDATE {{schema}}.lanes WITH (ROWLOCK)
                    SET
                        @lane_id = lane_id,
                        @lane_position = last_position = last_position + 1
                    WHERE lane_id = @lane_found;

                IF @lane_found IS NULL
                    BEGIN
                        SET XACT_ABORT OFF;
                        BEGIN TRY
                            INSERT INTO {{schema}}.lanes (namespace_id, lane_name, created_at_utc)
                            VALUES (@ns_id, @lane, @now);
                        END TRY
                        BEGIN CATCH
                            SET XACT_ABORT ON;
                            IF ERROR_NUMBER() NOT IN (2601, 2627)
                                THROW;
                        END CATCH;
                        SET XACT_ABORT ON;
                    END;
            END;

        -- A keyed writer seeks its key under UPDLOCK with no range lock, so adjacent keys never block: a stored key,
        -- committed or not, is found or waited for. Two writers inserting one new key at once is a rare race the unique
        -- index settles; the CATCH below turns the loser's error into 51205, which is retried like a deadlock.
        IF @p_idempotency_key IS NOT NULL
            BEGIN
                IF @p_parent_job_id IS NOT NULL
                    BEGIN
                        SELECT
                            @existing_id = j.job_id,
                            @existing_ref = j.job_ref
                        FROM {{schema}}.jobs j WITH (UPDLOCK, FORCESEEK, INDEX (ux_jobs_idempotency_key_child))
                        WHERE
                            j.parent_job_id = @p_parent_job_id
                            AND j.idempotency_key = @p_idempotency_key
                            AND j.parent_job_id IS NOT NULL
                            AND j.idempotency_key IS NOT NULL;
                    END
                ELSE
                    BEGIN
                        SELECT
                            @existing_id = j.job_id,
                            @existing_ref = j.job_ref,
                            @existing_tenant = j.tenant_id
                        FROM {{schema}}.jobs j WITH (UPDLOCK, FORCESEEK, INDEX (ux_jobs_idempotency_key_root))
                        WHERE
                            j.namespace_id = @ns_id
                            AND j.idempotency_key = @p_idempotency_key
                            AND j.parent_job_id IS NULL
                            AND j.idempotency_key IS NOT NULL;
                    END;
            END;

        IF @p_parent_job_id IS NOT NULL
            BEGIN
                /* A child its parent's handler starts lands only while that attempt holds the parent's row
                   (docs/sql-internals.md, "Job lock order" and "Execution fence"). */
                /* SQL Server update-locks that row before the parent's jobs row. */
                IF @p_parent_execution_number IS NOT NULL
                    BEGIN
                        IF NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs_state fr WITH (UPDLOCK, ROWLOCK)
                            WHERE
                                fr.job_id = @p_parent_job_id
                                AND fr.job_status_code = 50 /* JobStatus.Executing */
                                AND fr.execution_number = @p_parent_execution_number
                                AND fr.leased_by_worker_id = @p_parent_worker_id
                        )
                            THROW 50012, 'ACTA:EXECUTION_FENCED:enqueue_job: the parent job is no longer executing this attempt.', 1;
                    END;

                /* The parent's status is read in a statement after the one that locks its jobs row, so a child enqueued behind
                   its parent's cancel is refused (docs/sql-internals.md, "A read after a lock"). */
                /* SQL Server locks the parent's jobs row alone, so no engine pass waits for the enqueue's transaction. */
                SELECT
                    @lineage = COALESCE(pj.lineage_root_job_id, pj.job_id),
                    @parent_corr = pj.correlation_key,
                    @parent_tenant = pj.tenant_id
                FROM {{schema}}.jobs pj WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                WHERE pj.job_id = @p_parent_job_id;

                IF
                    @lineage IS NULL
                    OR NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.jobs_state pr WITH (FORCESEEK)
                        WHERE
                            pr.job_id = @p_parent_job_id
                            AND pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                    )
                    BEGIN
                        THROW 50002, 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.', 1;
                    END;
            END;

        -- Tenant checks run after the parent execution fence so a superseded attempt is always refused as fenced rather
        -- than masked by a later tenant suspension.
        IF @p_tenant_name IS NOT NULL
            BEGIN
                SELECT
                    @tenant_id = t.tenant_id,
                    @tenant_status = t.tenant_status_code
                FROM {{schema}}.tenants t
                WHERE t.tenant_name = @p_tenant_name;

                IF @tenant_id IS NULL
                    BEGIN
                        THROW 50004, 'ACTA:ENQ_TENANT_UNKNOWN:Enqueue rejected: one or more rows reference an unknown tenant.', 1;
                    END;

                IF @tenant_status <> 10 /* TenantStatus.Active */
                    BEGIN
                        THROW 50006, 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.', 1;
                    END;
            END;

        IF @def_tenant_req = 20 /* TenantRequirement.Required */ AND @tenant_id IS NULL AND @parent_tenant IS NULL
            BEGIN
                THROW 50007, 'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: the job definition requires a tenant and the row carries none.', 1;
            END;

        IF @def_tenant_req = 30 /* TenantRequirement.Forbidden */ AND @p_tenant_name IS NOT NULL
            BEGIN
                THROW 50008, 'ACTA:ENQ_TENANT_FORBIDDEN:Enqueue rejected: the job definition forbids a tenant and the row names one.', 1;
            END;

        IF @tenant_id IS NOT NULL AND @parent_tenant IS NOT NULL AND @tenant_id <> @parent_tenant AND @p_tenant_override = 0
            BEGIN
                THROW 50009,
                'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: a child TenantName differs from the parent tenant without an explicit override.',
                1;
            END;

        IF @p_parent_job_id IS NOT NULL AND @lane_id IS NOT NULL
            BEGIN
                WITH ancestors AS (
                    SELECT a.job_id, a.parent_job_id
                    FROM {{schema}}.jobs a WITH (FORCESEEK)
                    WHERE a.job_id = @p_parent_job_id
                    UNION ALL
                    SELECT a.job_id, a.parent_job_id
                    FROM {{schema}}.jobs a WITH (FORCESEEK)
                    INNER JOIN ancestors c ON a.job_id = c.parent_job_id
                )

                SELECT @ancestor_lane_hits = COUNT(*)
                FROM ancestors c
                INNER JOIN {{schema}}.jobs_state ar WITH (FORCESEEK) ON ar.job_id = c.job_id
                WHERE
                    ar.lane_id = @lane_id
                    AND ar.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                -- A lineage has no depth bound, so neither has the walk.
                OPTION (MAXRECURSION 0);

                IF @ancestor_lane_hits > 0
                    BEGIN
                        DECLARE
                            @ancestor_msg NVARCHAR(2048) = 'ACTA:ENQ_ANCESTOR_LANE:Enqueue rejected: a child names the lane of an'
                            + ' unfinished ancestor, so it would wait behind the ancestor that waits for it.';
                        THROW 50010, @ancestor_msg, 1;
                    END;
            END;

        -- A key another tenant's job holds is refused, naming neither: the caller learns only that it is taken.
        IF @existing_tenant IS NOT NULL AND @tenant_id IS NOT NULL AND @existing_tenant <> @tenant_id
            THROW 50009, 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: the idempotency key belongs to another tenant''s job.', 1;

        IF @existing_id IS NULL
            BEGIN
                -- Drawn as the column's default draws it (docs/sql-internals.md, "Job and event ids"): SCOPE_IDENTITY sees no
                -- sequence.
                SET @job_id = (@@SPID & 63) * CAST(100000000000000 AS BIGINT) + NEXT VALUE FOR {{schema}}.jobs_job_id_seq;
                INSERT INTO {{schema}}.jobs (
                    job_id, job_kind_code, job_ref, lineage_root_job_id, parent_job_id,
                    idempotency_key, correlation_key,
                    namespace_id, definition_id, tenant_id,
                    input_format_id, input,
                    concurrency_key, event_recording_code,
                    created_at_utc
                )
                VALUES (
                    @job_id, 10 /* JobKind.Ordinary */, @p_job_ref, @lineage, @p_parent_job_id,
                    @p_idempotency_key, COALESCE(@p_correlation_key, @parent_corr),
                    @ns_id, @def_id,
                    CASE
                        WHEN @def_tenant_req = 30 /* TenantRequirement.Forbidden */ THEN NULL
                        ELSE COALESCE(@tenant_id, @parent_tenant)
                    END,
                    COALESCE(
                        @p_input_format_id,
                        CASE WHEN @p_input IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END
                    ),
                    @p_input,
                    @p_concurrency_key, @def_event_recording,
                    @now
                );
            END;

        IF @job_id IS NOT NULL
            BEGIN
                IF @p_has_tags = 1
                    INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
                    SELECT
                        4 /* EntityKind.Job */,
                        @job_id,
                        t.tag_name,
                        t.tag_value,
                        t.tag_value_search
                    FROM @p_tags t;

                -- A laned job enters Ready only when no member of its lane is unfinished; otherwise it waits as Blocked, keeping
                -- its due instant for when the settle ahead of it promotes it.
                DECLARE @status TINYINT = 10 /* JobStatus.Ready */;
                IF
                    @lane_id IS NOT NULL
                    AND EXISTS (
                        SELECT 1
                        FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                        WHERE
                            m.lane_id = @lane_id
                            AND m.lane_id IS NOT NULL
                            AND m.job_status_code IN (
                                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                            )
                    )
                    SET @status = 15 /* JobStatus.Blocked */;

                INSERT INTO {{schema}}.jobs_state (
                    job_id, namespace_id, lane_id, lane_position, job_status_code, job_priority_code, next_run_at_utc,
                    execution_number, failure_count, retention_until_utc,
                    modified_at_utc, version
                )
                VALUES (
                    @job_id, @ns_id, @lane_id, @lane_position, @status,
                    COALESCE(@p_job_priority_code_override, @def_priority),
                    COALESCE(@p_next_run_at_utc, DATEADD(SECOND, COALESCE(@p_delay_seconds, 0), @now)),
                    0, 0, NULL,
                    @now, 0
                );
            END;

        SELECT
            0 AS ordinal,
            COALESCE(@job_id, @existing_id) AS job_id,
            CASE WHEN @job_id IS NOT NULL THEN @p_job_ref ELSE @existing_ref END AS job_ref,
            CASE
                WHEN @job_id IS NOT NULL
                    THEN 1 /* EnqueueJobAction.Inserted */
                ELSE 2 /* EnqueueJobAction.Deduplicated */
            END AS action;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        -- Another writer inserted the same new key first: retried like a deadlock, the call finds its job.
        IF ERROR_NUMBER() IN (2601, 2627)
            AND (
                ERROR_MESSAGE() LIKE N'%''ux[_]jobs[_]idempotency[_]key[_]root''%'
                OR ERROR_MESSAGE() LIKE N'%''ux[_]jobs[_]idempotency[_]key[_]child''%'
            )
            THROW 51205, 'ACTA:DEDUP_RACE:Another transaction stored the idempotency key first.', 1;
        THROW;
    END CATCH;
END;
