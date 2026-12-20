SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @next_retention_utc DATETIME2(0) = NULL;
    DECLARE @next_job_id BIGINT = 0;
    -- The index keys are whole seconds, DATETIME2(0), and a forced seek on them compiles only against values of that
    -- type. Every test of the cutoff below reads this one value, the second the cutoff falls in (half a second earlier,
    -- rounded), so a job and the jobs it keeps are judged at one instant (docs/sql-internals.md, "Job and event ids").
    DECLARE @cutoff_utc DATETIME2(0) = DATEADD(MILLISECOND, -500, @p_cutoff_utc);
    DECLARE @after_utc DATETIME2(0) = @p_after_retention_utc;
    DECLARE @candidates TABLE (job_id BIGINT NOT NULL PRIMARY KEY, retention_until_utc DATETIME2(0) NOT NULL);
    DECLARE @candidate_links TABLE (job_id BIGINT NOT NULL PRIMARY KEY, parent_job_id BIGINT NULL, lineage_root_job_id BIGINT NULL);
    DECLARE @job_del TABLE (job_id BIGINT NOT NULL);
    DECLARE @alert_del TABLE (alert_id BIGINT NOT NULL PRIMARY KEY, deduplication_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL);
    DECLARE @alert_seen TABLE (alert_id BIGINT NOT NULL PRIMARY KEY);
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));

    -- The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"): a schedule
    -- written for a stopped recurring job commits before the batch reads or starts after the batch ends.
    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Shared', 'Transaction', -1;
    IF @lock_result < 0
        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

    /* A batch of this namespace's expired jobs from ix_jobs_state_retention, in its order after the cursor. A full
       batch answers its last candidate, so the next call reads on past it; a shorter one reached the end of the
       expired range and answers no cursor. */
    /* Read without update locks, skipping a key another transaction holds. */
    INSERT INTO @candidates (job_id, retention_until_utc)
    SELECT TOP (@p_batch_size) k.job_id, k.retention_until_utc
    FROM {{schema}}.jobs_state k WITH (READCOMMITTEDLOCK, READPAST, FORCESEEK (ix_jobs_state_retention (namespace_id, retention_until_utc)))
    WHERE
        k.namespace_id = @p_namespace_id
        AND k.retention_until_utc IS NOT NULL
        AND k.retention_until_utc < @cutoff_utc
        AND k.retention_until_utc >= @after_utc
        AND (k.retention_until_utc > @after_utc OR k.job_id > @p_after_job_id)
    ORDER BY k.retention_until_utc, k.job_id;

    IF (SELECT COUNT(*) FROM @candidates) = @p_batch_size
        SELECT TOP (1) @next_retention_utc = c.retention_until_utc, @next_job_id = c.job_id
        FROM @candidates c
        ORDER BY c.retention_until_utc DESC, c.job_id DESC;

    -- Read each candidate's immutable tree links once without blocking on a held jobs row (e.g. UpdateJobInput under
    -- RCSI-off); a skipped candidate never reaches @job_del, so no candidate can bypass the ancestor check.
    INSERT INTO @candidate_links (job_id, parent_job_id, lineage_root_job_id)
    SELECT k.job_id, j.parent_job_id, j.lineage_root_job_id
    FROM @candidates k
    INNER JOIN {{schema}}.jobs j WITH (READCOMMITTEDLOCK, READPAST, FORCESEEK) ON j.job_id = k.job_id;

    -- A job with an undispositioned alert skip stays until the projector replays or supersedes it.
    IF @p_protected_job_ids IS NOT NULL
        DELETE l
        FROM @candidate_links l
        WHERE EXISTS (
            SELECT 1
            FROM OPENJSON(@p_protected_job_ids) WITH (job_id BIGINT '$.job_id') p
            WHERE p.job_id = l.job_id
        );

    /* A job in a tree stays until its direct parent and every non-permanent ancestor above it (its lineage root
       included, even across a missing middle row) have finished and are due. */
    /* Ancestors are staged from jobs alone before reading jobs_state, so RCSI-off never holds S on jobs while
       waiting on jobs_state or UPDLOCK on a leaf. */
    IF EXISTS (SELECT 1 FROM @candidate_links WHERE parent_job_id IS NOT NULL OR lineage_root_job_id IS NOT NULL)
        BEGIN
            DECLARE @ancestors TABLE (
                candidate_job_id BIGINT NOT NULL,
                ancestor_job_id BIGINT NOT NULL,
                parent_job_id BIGINT NULL,
                job_kind_code TINYINT NOT NULL,
                is_direct BIT NOT NULL,
                step INT NOT NULL,
                PRIMARY KEY (candidate_job_id, ancestor_job_id)
            );
            INSERT INTO @ancestors (candidate_job_id, ancestor_job_id, parent_job_id, job_kind_code, is_direct, step)
            SELECT l.job_id, a.job_id, a.parent_job_id, a.job_kind_code, 1, 1
            FROM @candidate_links l
            INNER JOIN {{schema}}.jobs a WITH (FORCESEEK) ON a.job_id = l.parent_job_id
            WHERE l.parent_job_id IS NOT NULL;
            DECLARE @added INT = @@ROWCOUNT;
            DECLARE @step INT = 1;
            WHILE @added > 0
                BEGIN
                    INSERT INTO @ancestors (candidate_job_id, ancestor_job_id, parent_job_id, job_kind_code, is_direct, step)
                    SELECT c.candidate_job_id, a.job_id, a.parent_job_id, a.job_kind_code, 0, @step + 1
                    FROM @ancestors c
                    INNER JOIN {{schema}}.jobs a WITH (FORCESEEK) ON a.job_id = c.parent_job_id
                    WHERE
                        c.step = @step
                        AND c.parent_job_id IS NOT NULL
                        AND NOT EXISTS (
                            SELECT 1
                            FROM @ancestors seen
                            WHERE seen.candidate_job_id = c.candidate_job_id AND seen.ancestor_job_id = a.job_id
                        );
                    SET @added = @@ROWCOUNT;
                    SET @step += 1;
                END;
            INSERT INTO @ancestors (candidate_job_id, ancestor_job_id, parent_job_id, job_kind_code, is_direct, step)
            SELECT l.job_id, rj.job_id, rj.parent_job_id, rj.job_kind_code, 0, 0
            FROM @candidate_links l
            INNER JOIN {{schema}}.jobs rj WITH (FORCESEEK) ON rj.job_id = l.lineage_root_job_id
            WHERE
                l.lineage_root_job_id IS NOT NULL
                AND rj.job_kind_code <> 20 /* JobKind.Permanent */
                AND NOT EXISTS (
                    SELECT 1
                    FROM @ancestors seen
                    WHERE seen.candidate_job_id = l.job_id AND seen.ancestor_job_id = rj.job_id
                );
            DELETE l
            FROM @candidate_links l
            WHERE EXISTS (
                SELECT 1
                FROM @ancestors a
                INNER JOIN {{schema}}.jobs_state ar WITH (FORCESEEK) ON ar.job_id = a.ancestor_job_id
                WHERE
                    a.candidate_job_id = l.job_id
                    AND (a.is_direct = 1 OR a.job_kind_code <> 20 /* JobKind.Permanent */)
                    AND (
                        ar.job_status_code NOT IN (
                            100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                        )
                        OR ar.retention_until_utc IS NULL
                        OR ar.retention_until_utc >= @cutoff_utc
                    )
            );
        END;

    /* Each candidate is locked through its state row, where the status and the deadline are read again, and then its
       own row. */
    /* A locking read seeks (docs/sql-internals.md, "Locking reads seek"). The candidates were read without update
       locks, so the index holds none. */
    INSERT INTO @job_del (job_id)
    SELECT j.job_id
    FROM @candidate_links k
    INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, READPAST, FORCESEEK) ON r.job_id = k.job_id
    INNER JOIN {{schema}}.jobs j WITH (UPDLOCK, READPAST, FORCESEEK) ON j.job_id = r.job_id
    WHERE
        r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        AND r.retention_until_utc IS NOT NULL
        AND r.retention_until_utc < @cutoff_utc
        -- Lineage guard: parent_job_id carries no FK, so purging a parent whose children still exist would orphan their
        -- lineage. Only leaves delete; a fully-expired subtree drains bottom-up across successive batches.
        AND NOT EXISTS (
            SELECT 1 FROM {{schema}}.jobs c WITH (FORCESEEK (ix_jobs_parent (parent_job_id)))
            WHERE c.parent_job_id = j.job_id AND c.parent_job_id IS NOT NULL
        )
        -- A stopped recurring job stays while its definition is live: the next deploy would register its declaration as
        -- a new job and undo the cancel or failure. Retiring the definition lets it drain.
        AND NOT EXISTS (
            SELECT 1 FROM {{schema}}.schedules s WITH (FORCESEEK (ix_schedules_job (job_id)))
            INNER JOIN {{schema}}.definitions d WITH (FORCESEEK) ON d.definition_id = j.definition_id
            WHERE
                s.job_id = j.job_id
                AND s.job_id IS NOT NULL
                AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
        )
    OPTION (FORCE ORDER, LOOP JOIN);

    /* A job stays while an alert of it is undelivered: the failure it reports has reached nobody yet. */
    /* The batch has given the walk its place, so a job kept here is passed. The batch's alert ids come from
       ix_alerts_job alone and their rows by primary key (docs/sql-internals.md, "Alert lock order"). */
    INSERT INTO @alert_seen (alert_id)
    SELECT k.alert_id
    FROM @job_del d
    INNER JOIN {{schema}}.alerts k WITH (FORCESEEK (ix_alerts_job (job_id))) ON k.job_id = d.job_id AND k.job_id IS NOT NULL;
    DELETE d
    FROM @job_del d
    WHERE d.job_id IN (
        SELECT a.job_id
        FROM @alert_seen s
        INNER JOIN {{schema}}.alerts a WITH (FORCESEEK (pk_alerts (alert_id))) ON a.alert_id = s.alert_id
        WHERE a.delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */)
    );

    /* Each delete below seeks its rows by job id. */
    /* An unhinted plan can scan the whole child table under update locks (docs/sql-internals.md, "Foreign keys in
       set-based writes"). */
    DELETE t FROM {{schema}}.tags t WITH (FORCESEEK (pk_tags (entity_code, entity_id)))
    INNER JOIN @job_del d ON t.entity_code = 4 /* EntityKind.Job */ AND t.entity_id = d.job_id;

    /* The jobs' settled alerts go with them, so no alert outlives its job. */
    /* The held job rows let none join since the ids were read. Each identity row is locked before its row
       (docs/sql-internals.md, "Alert lock order"), and the delete rechecks the job, since a deduplicated raise moves
       an open alert. */
    INSERT INTO @alert_del (alert_id, deduplication_key)
    SELECT a.alert_id, a.deduplication_key
    FROM @alert_seen s
    INNER JOIN {{schema}}.alerts a WITH (FORCESEEK (pk_alerts (alert_id))) ON a.alert_id = s.alert_id
    WHERE EXISTS (SELECT 1 FROM @job_del j WHERE j.job_id = a.job_id);
    DECLARE @alert_identities INT = (
        SELECT COUNT(*)
        FROM @alert_del d
        INNER JOIN {{schema}}.alerts a WITH (UPDLOCK, FORCESEEK (ix_alerts_deduplication_key_identity (namespace_id, deduplication_key)))
            ON
                a.namespace_id = @p_namespace_id
                AND a.deduplication_key = d.deduplication_key
                AND a.alert_id = d.alert_id
        WHERE d.deduplication_key IS NOT NULL
    );
    DELETE a FROM {{schema}}.alerts a WITH (FORCESEEK (pk_alerts (alert_id))) INNER JOIN @alert_del d ON d.alert_id = a.alert_id
    WHERE EXISTS (SELECT 1 FROM @job_del j WHERE j.job_id = a.job_id);
    DELETE c FROM {{schema}}.checkpoints c WITH (FORCESEEK) INNER JOIN @job_del d ON d.job_id = c.job_id;
    DELETE s FROM {{schema}}.steps s WITH (FORCESEEK) INNER JOIN @job_del d ON d.job_id = s.job_id;
    DELETE st FROM {{schema}}.schedules_state st WITH (FORCESEEK (pk_schedules_state (schedule_id)))
    INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ix_schedules_job (job_id))) ON s.schedule_id = st.schedule_id
    INNER JOIN @job_del d ON d.job_id = s.job_id;
    DELETE s FROM {{schema}}.schedules s WITH (FORCESEEK) INNER JOIN @job_del d ON d.job_id = s.job_id
    OPTION (LOOP JOIN);
    DELETE r FROM {{schema}}.jobs_state r WITH (FORCESEEK) INNER JOIN @job_del d ON d.job_id = r.job_id;
    DELETE j FROM {{schema}}.jobs j WITH (FORCESEEK) INNER JOIN @job_del d ON d.job_id = j.job_id
    OPTION (LOOP JOIN);

    SELECT (SELECT COUNT(*) FROM @job_del) AS deleted_count, @next_retention_utc AS next_retention_utc, @next_job_id AS next_job_id;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
