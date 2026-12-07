-- Lock order: the batch's lanes in id order, dedup locks in key order, the parent's jobs_state row (when fenced),
-- then parent jobs rows (docs/sql-internals.md, "Lane lock order" and "Execution fence").
CREATE OR ALTER PROCEDURE {{schema}}.enqueue_jobs
    @p_batch {{schema}}.enqueue_jobs READONLY,
    @p_tags {{schema}}.enqueue_tags READONLY,
    @p_has_tags BIT = 1,
    @p_parent_execution_number BIGINT = NULL,
    @p_parent_worker_id INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();

        -- Own a local transaction only when invoked outside one. Inside a caller's transaction (direct
        -- transactional enqueue) the entry count is > 0: run the work but neither commit nor roll back it;
        -- on error rethrow and let the caller roll back the whole transaction.

        -- Resolve each distinct (namespace, job) pair once instead of seeking namespaces and definitions per row.
        DECLARE @routes TABLE (
            namespace_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
            job_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
            ns_id INT NOT NULL,
            ns_status TINYINT NOT NULL,
            def_id INT NOT NULL,
            def_priority SMALLINT NOT NULL,
            def_event_recording TINYINT NOT NULL,
            def_status TINYINT NOT NULL,
            def_tenant_req TINYINT NOT NULL,
            def_lane VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
            PRIMARY KEY (namespace_name, job_name)
        );

        INSERT INTO @routes (
            namespace_name, job_name, ns_id, ns_status, def_id,
            def_priority, def_event_recording, def_status, def_tenant_req, def_lane
        )
        SELECT
            d.namespace_name,
            d.job_name,
            ns.namespace_id,
            ns.namespace_status_code,
            jd.definition_id,
            jd.job_priority_code_effective,
            jd.event_recording_code_effective,
            jd.definition_status_code,
            jd.tenant_requirement_code,
            jd.lane_name
        FROM (
            SELECT DISTINCT b.namespace_name, b.job_name
            FROM @p_batch b
        ) d
        -- Seeks each distinct namespace and definition, as enqueue_job does.
        INNER JOIN {{schema}}.namespaces ns WITH (FORCESEEK (ux_namespaces_name (namespace_name))) ON ns.namespace_name = d.namespace_name
        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
            ON
                jd.namespace_id = ns.namespace_id
                AND jd.definition_name = d.job_name;

        IF EXISTS (
            SELECT 1
            FROM @p_batch b
            WHERE NOT EXISTS (
                SELECT 1
                FROM @routes rt
                WHERE rt.namespace_name = b.namespace_name AND rt.job_name = b.job_name
            )
        )
            BEGIN
                DECLARE
                    @route_msg NVARCHAR(2048) = 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown'
                    + ' namespace or job. Have the jobs been deployed there (jobs deploy)?';
                THROW 50001, @route_msg, 1;
            END;

        -- Plain batch: no parents, no tenants, no row or definition lanes, and no parent execution fence.
        DECLARE @plain BIT = CASE
            WHEN @p_parent_execution_number IS NULL
                AND NOT EXISTS (
                    SELECT 1
                    FROM @p_batch
                    WHERE parent_job_id IS NOT NULL OR tenant_name IS NOT NULL OR lane_name IS NOT NULL
                )
                AND NOT EXISTS (SELECT 1 FROM @routes WHERE def_lane IS NOT NULL)
                THEN 1
            ELSE 0
        END;

        DECLARE @has_keys BIT = CASE WHEN EXISTS (SELECT 1 FROM @p_batch WHERE idempotency_key IS NOT NULL) THEN 1 ELSE 0 END;

        DECLARE @inserted TABLE (
            ordinal INT NOT NULL PRIMARY KEY,
            job_id BIGINT NOT NULL,
            job_ref UNIQUEIDENTIFIER NOT NULL
        );

        DECLARE @existing TABLE (
            ordinal INT NOT NULL PRIMARY KEY,
            job_id BIGINT NOT NULL,
            job_ref UNIQUEIDENTIFIER NOT NULL
        );

        DECLARE @dedup_locks TABLE (name NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);
        DECLARE @dedup_lock NVARCHAR(255), @dedup_lock_result INT;

        IF @plain = 1
            BEGIN
                -- Plain batch: no parents, no tenants, no lanes. Skip @resolved, @lanes, @parents, and tenant lookups.
                IF EXISTS (SELECT 1 FROM @routes WHERE ns_status <> 10 /* NamespaceStatusCode.Active */)
                    THROW 50005, 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.', 1;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_status <> 10 /* DefinitionStatusCode.Active */)
                    THROW 50003, 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.', 1;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_tenant_req = 20 /* TenantRequirementCode.Required */)
                    THROW 50007,
                    'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: one or more rows target a definition that requires a tenant and carry none.',
                    1;

                IF @has_keys = 0
                    BEGIN
                        -- Unkeyed plain batch: MERGE ... ON 1 = 0 outputs source ordinal with job_id directly in O(N).
                        MERGE INTO {{schema}}.jobs AS tgt
                        USING (
                            SELECT
                                b.ordinal,
                                b.job_ref,
                                b.correlation_key,
                                rt.ns_id,
                                rt.def_id,
                                b.input_format_id,
                                b.input,
                                b.concurrency_key,
                                rt.def_event_recording
                            FROM @p_batch b
                            INNER JOIN @routes rt
                                ON
                                    rt.namespace_name = b.namespace_name
                                    AND rt.job_name = b.job_name
                        ) AS src
                        ON 1 = 0
                        WHEN NOT MATCHED THEN
                            INSERT (
                                job_kind_code, job_ref, lineage_root_job_id, parent_job_id,
                                idempotency_key, correlation_key,
                                namespace_id, definition_id, tenant_id,
                                input_format_id, input,
                                concurrency_key, event_recording_code,
                                created_at_utc
                            )
                            VALUES (
                                10 /* JobKindCode.Ordinary */, src.job_ref, NULL, NULL,
                                NULL, src.correlation_key,
                                src.ns_id, src.def_id, NULL,
                                src.input_format_id, src.input,
                                src.concurrency_key, src.def_event_recording,
                                @now
                            )
                        OUTPUT src.ordinal, INSERTED.job_id, INSERTED.job_ref
                        INTO @inserted (ordinal, job_id, job_ref);
                    END
                ELSE
                    BEGIN
                        -- Keyed plain batch: exact key-only app-locks in name order + UPDLOCK seek (no range locks,
                        -- uniform across Acta-owned and caller transactions), then O(N) MERGE ... OUTPUT.
                        INSERT INTO @dedup_locks (name)
                        SELECT DISTINCT CONCAT(N'{{schema}}.dedup:n', rt.ns_id, N':', b.idempotency_key)
                        FROM @p_batch b
                        INNER JOIN @routes rt ON rt.namespace_name = b.namespace_name AND rt.job_name = b.job_name
                        WHERE b.idempotency_key IS NOT NULL;

                        SET @dedup_lock = (SELECT MIN(name) FROM @dedup_locks);
                        WHILE @dedup_lock IS NOT NULL
                            BEGIN
                                EXEC @dedup_lock_result = sp_getapplock @dedup_lock, 'Exclusive', 'Transaction', -1;
                                IF @dedup_lock_result < 0
                                    THROW 51205, 'ACTA:DEDUP_LOCK:The idempotency key lock was not granted (deadlock victim or cancelled).', 1;
                                SET @dedup_lock = (SELECT MIN(name) FROM @dedup_locks WHERE name > @dedup_lock);
                            END;

                        INSERT INTO @existing (ordinal, job_id, job_ref)
                        SELECT b.ordinal, j.job_id, j.job_ref
                        FROM @p_batch b
                        INNER JOIN @routes rt ON rt.namespace_name = b.namespace_name AND rt.job_name = b.job_name
                        INNER JOIN {{schema}}.jobs j WITH (UPDLOCK, FORCESEEK (ux_jobs_idempotency_key_root (namespace_id, idempotency_key)))
                            ON
                                j.namespace_id = rt.ns_id
                                AND j.idempotency_key = b.idempotency_key
                                AND j.parent_job_id IS NULL
                                AND j.idempotency_key IS NOT NULL
                        WHERE b.idempotency_key IS NOT NULL;

                        MERGE INTO {{schema}}.jobs AS tgt
                        USING (
                            SELECT
                                b.ordinal,
                                b.job_ref,
                                b.idempotency_key,
                                b.correlation_key,
                                rt.ns_id,
                                rt.def_id,
                                b.input_format_id,
                                b.input,
                                b.concurrency_key,
                                rt.def_event_recording
                            FROM @p_batch b
                            INNER JOIN @routes rt ON rt.namespace_name = b.namespace_name AND rt.job_name = b.job_name
                            WHERE NOT EXISTS (SELECT 1 FROM @existing e WHERE e.ordinal = b.ordinal)
                        ) AS src
                        ON 1 = 0
                        WHEN NOT MATCHED THEN
                            INSERT (
                                job_kind_code, job_ref, lineage_root_job_id, parent_job_id,
                                idempotency_key, correlation_key,
                                namespace_id, definition_id, tenant_id,
                                input_format_id, input,
                                concurrency_key, event_recording_code,
                                created_at_utc
                            )
                            VALUES (
                                10 /* JobKindCode.Ordinary */, src.job_ref, NULL, NULL,
                                src.idempotency_key, src.correlation_key,
                                src.ns_id, src.def_id, NULL,
                                src.input_format_id, src.input,
                                src.concurrency_key, src.def_event_recording,
                                @now
                            )
                        OUTPUT src.ordinal, INSERTED.job_id, INSERTED.job_ref
                        INTO @inserted (ordinal, job_id, job_ref);
                    END;

                INSERT INTO {{schema}}.jobs_state (
                    job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                    execution_number, failure_count, retention_until_utc,
                    modified_at_utc, version
                )
                SELECT
                    i.job_id,
                    rt.ns_id,
                    10 /* JobStatusCode.Ready */,
                    COALESCE(b.job_priority_code_override, rt.def_priority),
                    COALESCE(b.next_run_at_utc, DATEADD(SECOND, COALESCE(b.delay_seconds, 0), @now)),
                    0,
                    0,
                    NULL,
                    @now,
                    0
                FROM @inserted i
                INNER JOIN @p_batch b ON b.ordinal = i.ordinal
                INNER JOIN @routes rt
                    ON
                        rt.namespace_name = b.namespace_name
                        AND rt.job_name = b.job_name
                ORDER BY i.job_id;

                IF @p_has_tags = 1
                    INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
                    SELECT
                        4 /* EntityCode.Job */,
                        i.job_id,
                        t.tag_name,
                        t.tag_value,
                        t.tag_value_search
                    FROM @p_tags t
                    INNER JOIN @inserted i ON i.ordinal = t.ordinal;

                IF @has_keys = 0
                    SELECT
                        i.ordinal,
                        i.job_id,
                        i.job_ref,
                        1 /* EnqueueJobAction.Inserted */ AS action
                    FROM @inserted i
                    ORDER BY i.ordinal;
                ELSE
                    SELECT
                        b.ordinal,
                        COALESCE(i.job_id, e.job_id) AS job_id,
                        COALESCE(i.job_ref, e.job_ref) AS job_ref,
                        CASE
                            WHEN i.job_id IS NOT NULL
                                THEN 1 /* EnqueueJobAction.Inserted */
                            ELSE 2 /* EnqueueJobAction.Deduplicated */
                        END AS action
                    FROM @p_batch b
                    LEFT JOIN @inserted i ON i.ordinal = b.ordinal
                    LEFT JOIN @existing e ON e.ordinal = b.ordinal
                    ORDER BY b.ordinal;
            END
        ELSE
            BEGIN
                DECLARE @resolved TABLE (
                    ordinal INT PRIMARY KEY,
                    ns_id INT NOT NULL,
                    ns_status TINYINT NOT NULL,
                    def_id INT NOT NULL,
                    def_priority SMALLINT NOT NULL,
                    def_event_recording TINYINT NOT NULL,
                    def_status TINYINT NOT NULL,
                    def_tenant_req TINYINT NOT NULL,
                    tenant_id INT NULL,
                    lane VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                    lane_id BIGINT NULL,
                    lane_position BIGINT NULL,
                    lane_head BIT NOT NULL DEFAULT 0
                );

                INSERT INTO @resolved (ordinal, ns_id, ns_status, def_id, def_priority, def_event_recording, def_status, def_tenant_req, lane)
                SELECT
                    b.ordinal,
                    rt.ns_id,
                    rt.ns_status,
                    rt.def_id,
                    rt.def_priority,
                    rt.def_event_recording,
                    rt.def_status,
                    rt.def_tenant_req,
                    COALESCE(b.lane_name, rt.def_lane)
                FROM @p_batch b
                INNER JOIN @routes rt
                    ON
                        rt.namespace_name = b.namespace_name
                        AND rt.job_name = b.job_name;

                -- A suspended namespace refuses new roots only: a child is the work of a parent already admitted.
                IF
                    EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        WHERE r.ns_status <> 10 /* NamespaceStatusCode.Active */ AND b.parent_job_id IS NULL
                    )
                    BEGIN
                        THROW 50005, 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.', 1;
                    END;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_status <> 10 /* DefinitionStatusCode.Active */)
                    BEGIN
                        THROW 50003, 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.', 1;
                    END;

                -- Missing lanes are inserted in namespace and name order without a range lock, then locked in id order.
                DECLARE @lanes TABLE (
                    ns_id INT NOT NULL,
                    lane_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                    lane_id BIGINT NULL,
                    PRIMARY KEY (ns_id, lane_name)
                );

                INSERT INTO @lanes (ns_id, lane_name)
                SELECT DISTINCT r.ns_id, r.lane
                FROM @resolved r
                WHERE r.lane IS NOT NULL;

                DECLARE @laned BIT = CASE WHEN EXISTS (SELECT 1 FROM @lanes) THEN 1 ELSE 0 END;
                DECLARE @lanes_pending BIT = @laned;
                DECLARE @lane_cursor BIGINT, @lane_next BIGINT, @lane_locked BIGINT;

                -- Ready versus Blocked is read after the lane locks, which a SNAPSHOT transaction (level 5) never sees.
                IF @lanes_pending = 1
                    AND (SELECT s.transaction_isolation_level FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID) = 5
                    THROW 50011, 'ACTA:ENQ_LANE_ISOLATION:Enqueue rejected: a laned enqueue cannot run in a SNAPSHOT caller transaction.', 1;

                WHILE @lanes_pending = 1
                    BEGIN
                        SET XACT_ABORT OFF;
                        BEGIN TRY
                            INSERT INTO {{schema}}.lanes (namespace_id, lane_name, created_at_utc)
                            SELECT e.ns_id, e.lane_name, @now
                            FROM @lanes e
                            WHERE NOT EXISTS (
                                SELECT 1
                                FROM {{schema}}.lanes l WITH (FORCESEEK)
                                WHERE
                                    l.namespace_id = e.ns_id
                                    AND l.lane_name = e.lane_name
                            )
                            ORDER BY e.ns_id, e.lane_name;
                        END TRY
                        BEGIN CATCH
                            SET XACT_ABORT ON;
                            IF ERROR_NUMBER() NOT IN (2601, 2627)
                                THROW;
                        END CATCH;
                        SET XACT_ABORT ON;

                        UPDATE e
                        SET lane_id = l.lane_id
                        -- Both lane reads seek their own names, so a caller's transaction never waits on another lane's insert.
                        FROM @lanes e
                        LEFT JOIN {{schema}}.lanes l WITH (FORCESEEK)
                            ON
                                l.namespace_id = e.ns_id
                                AND l.lane_name = e.lane_name;

                        SET @lanes_pending = CASE WHEN EXISTS (SELECT 1 FROM @lanes WHERE lane_id IS NULL) THEN 1 ELSE 0 END;
                        SET @lane_cursor = 0;
                        WHILE @lanes_pending = 0
                            BEGIN
                                SET @lane_next = NULL;
                                SELECT TOP (1) @lane_next = e.lane_id
                                FROM @lanes e
                                WHERE e.lane_id > @lane_cursor
                                ORDER BY e.lane_id;

                                IF @lane_next IS NULL
                                    BREAK;

                                SET @lane_locked = NULL;
                                SELECT @lane_locked = l.lane_id
                                FROM {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK)
                                WHERE l.lane_id = @lane_next;

                                IF @lane_locked IS NULL
                                    SET @lanes_pending = 1;
                                SET @lane_cursor = @lane_next;
                            END;
                    END;

                IF @laned = 1
                    UPDATE r
                    SET lane_id = e.lane_id
                    FROM @resolved r
                    INNER JOIN @lanes e
                        ON
                            e.ns_id = r.ns_id
                            AND e.lane_name = r.lane;

                -- Every keyed writer takes exact key-only app-locks in name order + UPDLOCK seeks (no HOLDLOCK
                -- range locks, uniform across Acta-owned and caller transactions).
                IF @has_keys = 1
                    BEGIN
                        INSERT INTO @dedup_locks (name)
                        SELECT DISTINCT
                            CONCAT(
                                N'{{schema}}.dedup:',
                                CASE WHEN b.parent_job_id IS NULL THEN CONCAT(N'n', r.ns_id) ELSE CONCAT(N'p', b.parent_job_id) END,
                                N':',
                                b.idempotency_key
                            )
                        FROM @p_batch b
                        INNER JOIN @resolved r ON r.ordinal = b.ordinal
                        WHERE b.idempotency_key IS NOT NULL;

                        SET @dedup_lock = (SELECT MIN(name) FROM @dedup_locks);
                        WHILE @dedup_lock IS NOT NULL
                            BEGIN
                                EXEC @dedup_lock_result = sp_getapplock @dedup_lock, 'Exclusive', 'Transaction', -1;
                                IF @dedup_lock_result < 0
                                    THROW 51205, 'ACTA:DEDUP_LOCK:The idempotency key lock was not granted (deadlock victim or cancelled).', 1;
                                SET @dedup_lock = (SELECT MIN(name) FROM @dedup_locks WHERE name > @dedup_lock);
                            END;

                        INSERT INTO @existing (ordinal, job_id, job_ref)
                        SELECT b.ordinal, j.job_id, j.job_ref
                        FROM @p_batch b
                        INNER JOIN {{schema}}.jobs j WITH (UPDLOCK, FORCESEEK (ux_jobs_idempotency_key_child (parent_job_id, idempotency_key)))
                            ON
                                j.parent_job_id = b.parent_job_id
                                AND j.idempotency_key = b.idempotency_key
                                AND j.parent_job_id IS NOT NULL
                                AND j.idempotency_key IS NOT NULL
                        WHERE b.idempotency_key IS NOT NULL AND b.parent_job_id IS NOT NULL;

                        INSERT INTO @existing (ordinal, job_id, job_ref)
                        SELECT b.ordinal, j.job_id, j.job_ref
                        FROM @p_batch b
                        INNER JOIN @resolved r ON r.ordinal = b.ordinal
                        INNER JOIN {{schema}}.jobs j WITH (UPDLOCK, FORCESEEK (ux_jobs_idempotency_key_root (namespace_id, idempotency_key)))
                            ON
                                j.namespace_id = r.ns_id
                                AND j.idempotency_key = b.idempotency_key
                                AND j.parent_job_id IS NULL
                                AND j.idempotency_key IS NOT NULL
                        WHERE b.idempotency_key IS NOT NULL AND b.parent_job_id IS NULL;
                    END;

                IF @p_parent_execution_number IS NOT NULL
                    BEGIN
                        -- A child batch its parent's handler starts lands only while that attempt holds the parent's row,
                        -- update-locked after lanes and dedup locks and before the parent's jobs row (docs/sql-internals.md,
                        -- "Job lock order" and "Execution fence").
                        DECLARE
                            @fence_parent_id BIGINT = NULL,
                            @fence_null_parents INT = 0,
                            @fence_distinct_parents INT = 0;
                        SELECT
                            @fence_parent_id = MIN(b.parent_job_id),
                            @fence_distinct_parents = COUNT(DISTINCT b.parent_job_id),
                            @fence_null_parents = SUM(CASE WHEN b.parent_job_id IS NULL THEN 1 ELSE 0 END)
                        FROM @p_batch b;

                        IF @fence_null_parents > 0 OR @fence_distinct_parents <> 1 OR @fence_parent_id IS NULL
                            THROW 50002,
                            'Enqueue rejected: a fenced enqueue_jobs batch must carry one non-null parent_job_id across all rows.',
                            1;

                        IF NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs_state fr WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                            WHERE
                                fr.job_id = @fence_parent_id
                                AND fr.job_status_code = 50 /* JobStatusCode.Executing */
                                AND fr.execution_number = @p_parent_execution_number
                                AND fr.leased_by_worker_id = @p_parent_worker_id
                        )
                            THROW 50012, 'ACTA:EXECUTION_FENCED:enqueue_jobs: the parent job is no longer executing this attempt.', 1;
                    END;

                DECLARE @parents TABLE (
                    ordinal INT PRIMARY KEY,
                    lineage_root_job_id BIGINT NOT NULL,
                    correlation_key VARCHAR(64) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                    tenant_id INT NULL
                );

                IF EXISTS (SELECT 1 FROM @p_batch WHERE parent_job_id IS NOT NULL)
                    BEGIN
                        INSERT INTO @parents (ordinal, lineage_root_job_id, correlation_key, tenant_id)
                        SELECT
                            b.ordinal,
                            COALESCE(pj.lineage_root_job_id, pj.job_id),
                            pj.correlation_key,
                            pj.tenant_id
                        FROM @p_batch b
                        INNER JOIN {{schema}}.jobs_state pr WITH (FORCESEEK) ON pr.job_id = b.parent_job_id
                        INNER JOIN {{schema}}.jobs pj WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON pj.job_id = pr.job_id
                        WHERE
                            b.parent_job_id IS NOT NULL
                            AND pr.job_status_code NOT IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
                        ORDER BY pj.job_id DESC
                        OPTION (FORCE ORDER, LOOP JOIN);

                        IF (
                            SELECT COUNT(*) FROM @parents) < (
                            SELECT COUNT(*) FROM @p_batch
                            WHERE parent_job_id IS NOT NULL
                        )
                            BEGIN
                                THROW 50002, 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.', 1;
                            END;
                    END;

                -- Tenant checks run after the parent execution fence so a superseded attempt is always refused as
                -- fenced rather than masked by a later tenant suspension.
                IF
                    EXISTS (
                        SELECT 1 FROM @p_batch
                        WHERE tenant_name IS NOT NULL
                    )
                    BEGIN
                        -- Resolve named tenants once so checks judge the resolved ids consistently.
                        UPDATE r
                        SET tenant_id = t.tenant_id
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        INNER JOIN {{schema}}.tenants t ON t.tenant_name = b.tenant_name
                        WHERE b.tenant_name IS NOT NULL;

                        IF
                            EXISTS (
                                SELECT 1
                                FROM @p_batch b
                                INNER JOIN @resolved r ON r.ordinal = b.ordinal
                                WHERE b.tenant_name IS NOT NULL AND r.tenant_id IS NULL
                            )
                            BEGIN
                                THROW 50004, 'ACTA:ENQ_TENANT_UNKNOWN:Enqueue rejected: one or more rows reference an unknown tenant.', 1;
                            END;
                        IF
                            EXISTS (
                                SELECT 1 FROM @resolved r JOIN {{schema}}.tenants t ON t.tenant_id = r.tenant_id
                                WHERE t.tenant_status_code <> 10 /* TenantStatusCode.Active */
                            )
                            BEGIN
                                THROW 50006, 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.', 1;
                            END;
                    END;

                IF
                    @has_keys = 1
                    AND EXISTS (
                        SELECT 1
                        FROM @existing x
                        INNER JOIN @resolved r ON r.ordinal = x.ordinal
                        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = x.job_id
                        WHERE j.parent_job_id IS NULL AND j.tenant_id <> r.tenant_id
                    )
                    THROW 50009, 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more rows name an idempotency key another tenant''s job holds.', 1;

                IF
                    EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        LEFT JOIN @parents p ON p.ordinal = b.ordinal
                        WHERE
                            r.def_tenant_req = 20 /* TenantRequirementCode.Required */
                            AND r.tenant_id IS NULL
                            AND p.tenant_id IS NULL
                    )
                    BEGIN
                        THROW 50007,
                        'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: one or more rows target a definition that requires a tenant and carry none.',
                        1;
                    END;

                IF
                    EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        WHERE
                            r.def_tenant_req = 30 /* TenantRequirementCode.Forbidden */
                            AND b.tenant_name IS NOT NULL
                    )
                    BEGIN
                        THROW 50008,
                        'ACTA:ENQ_TENANT_FORBIDDEN:Enqueue rejected: one or more rows target a definition that forbids a tenant and name one.',
                        1;
                    END;

                IF
                    EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        INNER JOIN @parents p ON p.ordinal = b.ordinal
                        WHERE
                            r.tenant_id IS NOT NULL
                            AND p.tenant_id IS NOT NULL
                            AND r.tenant_id <> p.tenant_id
                            AND b.tenant_override = 0
                    )
                    BEGIN
                        DECLARE
                            @tenant_msg NVARCHAR(2048) = 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more child rows name a'
                            + ' TenantName that differs from the parent tenant without an explicit override.';
                        THROW 50009, @tenant_msg, 1;
                    END;

                -- A child may not wait behind an unfinished ancestor in its own lane: the ancestor waits for it.
                DECLARE @ancestor_lane_hits INT = 0;
                IF
                    @laned = 1
                    AND EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        WHERE
                            r.lane_id IS NOT NULL
                            AND b.parent_job_id IS NOT NULL
                    )
                    BEGIN
                        WITH ancestors AS (
                            SELECT r.lane_id, a.job_id, a.parent_job_id
                            FROM @resolved r
                            INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                            INNER JOIN {{schema}}.jobs a WITH (FORCESEEK) ON a.job_id = b.parent_job_id
                            WHERE r.lane_id IS NOT NULL
                            UNION ALL
                            SELECT c.lane_id, a.job_id, a.parent_job_id
                            FROM {{schema}}.jobs a WITH (FORCESEEK)
                            INNER JOIN ancestors c ON a.job_id = c.parent_job_id
                        )

                        SELECT @ancestor_lane_hits = COUNT(*)
                        FROM ancestors c
                        INNER JOIN {{schema}}.jobs_state ar WITH (FORCESEEK) ON ar.job_id = c.job_id
                        WHERE
                            ar.lane_id = c.lane_id
                            AND ar.job_status_code IN (
                                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                                30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
                            )
                        -- A lineage has no depth bound, so neither has the walk.
                        OPTION (MAXRECURSION 0);
                    END;

                IF @ancestor_lane_hits > 0
                    BEGIN
                        DECLARE
                            @ancestor_msg NVARCHAR(2048) = 'ACTA:ENQ_ANCESTOR_LANE:Enqueue rejected: one or more child rows name the lane of'
                            + ' an unfinished ancestor, so they would wait behind the ancestor that waits for them.';
                        THROW 50010, @ancestor_msg, 1;
                    END;

                IF @laned = 0
                    BEGIN
                        MERGE INTO {{schema}}.jobs AS tgt
                        USING (
                            SELECT
                                b.ordinal,
                                b.job_ref,
                                p.lineage_root_job_id,
                                b.parent_job_id,
                                b.idempotency_key,
                                COALESCE(b.correlation_key, p.correlation_key) AS correlation_key,
                                r.ns_id,
                                r.def_id,
                                CASE
                                    WHEN r.def_tenant_req = 30 /* TenantRequirementCode.Forbidden */ THEN NULL
                                    ELSE COALESCE(r.tenant_id, p.tenant_id)
                                END AS tenant_id,
                                b.input_format_id,
                                b.input,
                                b.concurrency_key,
                                r.def_event_recording
                            FROM @p_batch b
                            INNER JOIN @resolved r ON r.ordinal = b.ordinal
                            LEFT JOIN @parents p ON p.ordinal = b.ordinal
                            WHERE
                                @has_keys = 0
                                OR NOT EXISTS (SELECT 1 FROM @existing e WHERE e.ordinal = b.ordinal)
                        ) AS src
                        ON 1 = 0
                        WHEN NOT MATCHED THEN
                            INSERT (
                                job_kind_code, job_ref, lineage_root_job_id, parent_job_id,
                                idempotency_key, correlation_key,
                                namespace_id, definition_id, tenant_id,
                                input_format_id, input,
                                concurrency_key, event_recording_code,
                                created_at_utc
                            )
                            VALUES (
                                10 /* JobKindCode.Ordinary */, src.job_ref, src.lineage_root_job_id, src.parent_job_id,
                                src.idempotency_key, src.correlation_key,
                                src.ns_id, src.def_id, src.tenant_id,
                                src.input_format_id, src.input,
                                src.concurrency_key, src.def_event_recording,
                                @now
                            )
                        OUTPUT src.ordinal, INSERTED.job_id, INSERTED.job_ref
                        INTO @inserted (ordinal, job_id, job_ref);
                    END
                ELSE
                    BEGIN
                        DECLARE @map TABLE (
                            job_ref UNIQUEIDENTIFIER PRIMARY KEY,
                            job_id BIGINT NOT NULL
                        );

                        INSERT INTO {{schema}}.jobs (
                            job_kind_code, job_ref, lineage_root_job_id, parent_job_id,
                            idempotency_key, correlation_key,
                            namespace_id, definition_id, tenant_id,
                            input_format_id, input,
                            concurrency_key, event_recording_code,
                            created_at_utc
                        )
                        OUTPUT INSERTED.job_ref, INSERTED.job_id INTO @map (job_ref, job_id)
                        SELECT
                            10 /* JobKindCode.Ordinary */,
                            b.job_ref,
                            p.lineage_root_job_id,
                            b.parent_job_id,
                            b.idempotency_key,
                            COALESCE(b.correlation_key, p.correlation_key),
                            r.ns_id,
                            r.def_id,
                            CASE
                                WHEN r.def_tenant_req = 30 /* TenantRequirementCode.Forbidden */ THEN NULL
                                ELSE COALESCE(r.tenant_id, p.tenant_id)
                            END,
                            b.input_format_id,
                            b.input,
                            b.concurrency_key,
                            r.def_event_recording,
                            @now
                        FROM @p_batch b
                        INNER JOIN @resolved r ON r.ordinal = b.ordinal
                        LEFT JOIN @parents p ON p.ordinal = b.ordinal
                        WHERE
                            @has_keys = 0
                            OR NOT EXISTS (SELECT 1 FROM @existing e WHERE e.ordinal = b.ordinal)
                        -- Identity values follow this order, so job-id order equals the caller's batch order.
                        ORDER BY b.ordinal;

                        -- Drive from @p_batch into @map's PK so the ref-to-ordinal join stays O(N log N).
                        INSERT INTO @inserted (ordinal, job_id, job_ref)
                        SELECT b.ordinal, m.job_id, m.job_ref
                        FROM @p_batch b
                        INNER JOIN @map m ON m.job_ref = b.job_ref
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END;

                IF @laned = 0
                    INSERT INTO {{schema}}.jobs_state (
                        job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                        execution_number, failure_count, retention_until_utc,
                        modified_at_utc, version
                    )
                    SELECT
                        i.job_id,
                        r.ns_id,
                        10 /* JobStatusCode.Ready */,
                        COALESCE(b.job_priority_code_override, r.def_priority),
                        COALESCE(b.next_run_at_utc, DATEADD(SECOND, COALESCE(b.delay_seconds, 0), @now)),
                        0,
                        0,
                        NULL,
                        @now,
                        0
                    FROM @inserted i
                    INNER JOIN @p_batch b ON b.ordinal = i.ordinal
                    INNER JOIN @resolved r ON r.ordinal = i.ordinal
                    OPTION (FORCE ORDER, LOOP JOIN);
                ELSE
                    BEGIN
                        -- Each locked lane hands the batch one range of positions, one for every row the dedup probe kept.
                        DECLARE @lane_ranges TABLE (lane_id BIGINT PRIMARY KEY, last_position BIGINT NOT NULL);
                        UPDATE l
                        SET last_position = l.last_position + w.row_count
                        OUTPUT INSERTED.lane_id, INSERTED.last_position INTO @lane_ranges (lane_id, last_position)
                        FROM {{schema}}.lanes l WITH (FORCESEEK, ROWLOCK)
                        INNER JOIN (
                            SELECT h.lane_id, COUNT(*) AS row_count
                            FROM @resolved h
                            INNER JOIN @inserted i ON i.ordinal = h.ordinal
                            WHERE h.lane_id IS NOT NULL
                            GROUP BY h.lane_id
                        ) w ON w.lane_id = l.lane_id;

                        UPDATE r
                        SET lane_position = n.taken_position
                        FROM @resolved r
                        INNER JOIN (
                            SELECT
                                h.ordinal,
                                g.last_position + 1 - ROW_NUMBER() OVER (PARTITION BY h.lane_id ORDER BY h.ordinal DESC) AS taken_position
                            FROM @resolved h
                            INNER JOIN @lane_ranges g ON g.lane_id = h.lane_id
                            INNER JOIN @inserted i ON i.ordinal = h.ordinal
                        ) n ON n.ordinal = r.ordinal;

                        -- A lane's head is its first inserted row by position when no unfinished member is already there.
                        UPDATE r
                        SET lane_head = 1
                        FROM @resolved r
                        INNER JOIN (
                            SELECT h.lane_id, MIN(h.lane_position) AS lane_position
                            FROM @resolved h
                            WHERE h.lane_position IS NOT NULL
                            GROUP BY h.lane_id
                        ) f
                            ON
                                f.lane_id = r.lane_id
                                AND f.lane_position = r.lane_position
                        WHERE NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs_state x WITH (FORCESEEK)
                            WHERE
                                x.lane_id = r.lane_id
                                AND x.lane_id IS NOT NULL
                                AND x.job_status_code IN (
                                    10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                                    30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
                                )
                        );

                        -- Force nested loops so the lanes FK check seeks each parent row.
                        INSERT INTO {{schema}}.jobs_state (
                            job_id, namespace_id, lane_id, lane_position, job_status_code, job_priority_code, next_run_at_utc,
                            execution_number, failure_count, retention_until_utc,
                            modified_at_utc, version
                        )
                        SELECT
                            i.job_id,
                            r.ns_id,
                            r.lane_id,
                            r.lane_position,
                            CASE
                                WHEN r.lane_id IS NULL OR r.lane_head = 1 THEN 10 /* JobStatusCode.Ready */
                                ELSE 15 /* JobStatusCode.Blocked */
                            END,
                            COALESCE(b.job_priority_code_override, r.def_priority),
                            COALESCE(b.next_run_at_utc, DATEADD(SECOND, COALESCE(b.delay_seconds, 0), @now)),
                            0,
                            0,
                            NULL,
                            @now,
                            0
                        FROM @inserted i
                        INNER JOIN @p_batch b ON b.ordinal = i.ordinal
                        INNER JOIN @resolved r ON r.ordinal = i.ordinal
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END;

                IF @p_has_tags = 1
                    INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
                    SELECT
                        4 /* EntityCode.Job */,
                        i.job_id,
                        t.tag_name,
                        t.tag_value,
                        t.tag_value_search
                    FROM @p_tags t
                    INNER JOIN @inserted i ON i.ordinal = t.ordinal;

                SELECT
                    b.ordinal,
                    COALESCE(i.job_id, e.job_id) AS job_id,
                    COALESCE(i.job_ref, e.job_ref) AS job_ref,
                    CASE
                        WHEN i.job_id IS NOT NULL
                            THEN 1 /* EnqueueJobAction.Inserted */
                        ELSE 2 /* EnqueueJobAction.Deduplicated */
                    END AS action
                FROM @p_batch b
                LEFT JOIN @inserted i ON i.ordinal = b.ordinal
                LEFT JOIN @existing e ON e.ordinal = b.ordinal
                ORDER BY b.ordinal;
            END;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
