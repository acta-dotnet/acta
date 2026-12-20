SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF SCHEMA_ID('{{schema}}') IS NULL EXEC('CREATE SCHEMA {{schema}}');
GO

-- checkpoints
IF OBJECT_ID(N'{{schema}}.checkpoints', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.checkpoints (
    job_id bigint NOT NULL,
    checkpoint_kind_code tinyint NOT NULL,
    checkpoint_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    checkpoint_status_code tinyint NULL,
    due_at_utc datetime2(3) NULL,
    value_format_id tinyint CONSTRAINT df_checkpoints_value_format_id DEFAULT 0 NOT NULL,
    value varbinary(max) NULL,
    execution_number bigint NULL,
    created_at_utc datetime2(3) CONSTRAINT df_checkpoints_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_checkpoints_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_checkpoints_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_checkpoints PRIMARY KEY (job_id, checkpoint_kind_code, checkpoint_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_checkpoints_value_pair CHECK ((value_format_id = 0 AND value IS NULL) OR (value_format_id <> 0 AND value IS NOT NULL))
    , CONSTRAINT ck_checkpoints_kind_shape CHECK ((checkpoint_kind_code NOT IN (10, 40, 70) OR (checkpoint_status_code IS NULL AND due_at_utc IS NULL)) AND (checkpoint_kind_code NOT IN (20, 30, 50, 60) OR checkpoint_status_code IS NOT NULL) AND (checkpoint_kind_code <> 30 OR due_at_utc IS NOT NULL))
);
ALTER TABLE {{schema}}.checkpoints SET (LOCK_ESCALATION = DISABLE);
CREATE INDEX ix_checkpoints_pending_latches ON {{schema}}.checkpoints (job_id, checkpoint_name) WHERE checkpoint_kind_code = 50 AND checkpoint_status_code = 10 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- definitions
IF OBJECT_ID(N'{{schema}}.definitions', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.definitions (
    definition_id int IDENTITY(1,1) NOT NULL,
    namespace_id int NOT NULL,
    definition_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    definition_status_code tinyint NOT NULL,
    definition_hash varchar(128) NOT NULL,
    created_deployment_version varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    input_type_name nvarchar(512) NOT NULL,
    input_format_id tinyint NOT NULL,
    input_format_name varchar(128) NOT NULL,
    result_type_name nvarchar(512) NULL,
    result_format_id tinyint NOT NULL,
    result_format_name varchar(128) NOT NULL,
    tenant_requirement_code tinyint NOT NULL,
    manifest nvarchar(max) NOT NULL,
    input_template_json nvarchar(max) NULL,
    job_priority_code tinyint NOT NULL,
    job_priority_code_override tinyint NULL,
    job_priority_code_effective AS (COALESCE(job_priority_code_override, job_priority_code)) PERSISTED,
    max_attempts int NOT NULL,
    max_attempts_override int NULL,
    max_attempts_effective AS (COALESCE(max_attempts_override, max_attempts)) PERSISTED,
    concurrency_limit int NULL,
    concurrency_limit_override int NULL,
    concurrency_limit_effective AS (COALESCE(concurrency_limit_override, concurrency_limit)) PERSISTED,
    rate_limit varchar(16) NULL,
    rate_limit_override varchar(16) NULL,
    rate_limit_effective AS (COALESCE(rate_limit_override, rate_limit)) PERSISTED,
    rate_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    lane_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    backoff nvarchar(64) NOT NULL,
    backoff_override nvarchar(64) NULL,
    backoff_effective AS (COALESCE(backoff_override, backoff)) PERSISTED,
    execution_timeout_seconds int NOT NULL,
    execution_timeout_seconds_override int NULL,
    execution_timeout_seconds_effective AS (COALESCE(execution_timeout_seconds_override, execution_timeout_seconds)) PERSISTED,
    deadline_seconds int NOT NULL,
    deadline_seconds_override int NULL,
    deadline_seconds_effective AS (COALESCE(deadline_seconds_override, deadline_seconds)) PERSISTED,
    deadline_behavior_code tinyint NOT NULL,
    deadline_behavior_code_override tinyint NULL,
    deadline_behavior_code_effective AS (COALESCE(deadline_behavior_code_override, deadline_behavior_code)) PERSISTED,
    retention_seconds int NOT NULL,
    retention_seconds_override int NULL,
    retention_seconds_effective AS (COALESCE(retention_seconds_override, retention_seconds)) PERSISTED,
    event_recording_code tinyint NOT NULL,
    event_recording_code_override tinyint NULL,
    event_recording_code_effective AS (COALESCE(event_recording_code_override, event_recording_code)) PERSISTED,
    alert_profile_code tinyint NOT NULL,
    alert_profile_code_override tinyint NULL,
    alert_profile_code_effective AS (COALESCE(alert_profile_code_override, alert_profile_code)) PERSISTED,
    firing_failure_policy_code tinyint NOT NULL,
    scheduled_delivery_code tinyint NOT NULL,
    default_input_format_id tinyint CONSTRAINT df_definitions_default_input_format_id DEFAULT 0 NOT NULL,
    default_input varbinary(max) NULL,
    alert_channel_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    alert_channel_name_override varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    alert_channel_name_effective AS (COALESCE(alert_channel_name_override, alert_channel_name)) PERSISTED,
    runbook_url varchar(512) NULL,
    runbook_url_override varchar(512) NULL,
    runbook_url_effective AS (COALESCE(runbook_url_override, runbook_url)) PERSISTED,
    display_name nvarchar(128) NULL,
    display_name_override nvarchar(128) NULL,
    display_name_effective AS (COALESCE(display_name_override, display_name)) PERSISTED,
    description nvarchar(512) NULL,
    description_override nvarchar(512) NULL,
    description_effective AS (COALESCE(description_override, description)) PERSISTED,
    created_at_utc datetime2(3) CONSTRAINT df_definitions_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_definitions_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_definitions_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_definitions PRIMARY KEY (definition_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_definitions_priority_band CHECK (job_priority_code IN (10, 50, 70, 90, 100))
    , CONSTRAINT ck_definitions_priority_band_override CHECK (job_priority_code_override IS NULL OR job_priority_code_override IN (10, 50, 70, 90, 100))
    , CONSTRAINT ck_definitions_max_attempts CHECK (max_attempts BETWEEN 1 AND 32767)
    , CONSTRAINT ck_definitions_max_attempts_override CHECK (max_attempts_override IS NULL OR max_attempts_override BETWEEN 1 AND 32767)
    , CONSTRAINT ck_definitions_concurrency_limit CHECK (concurrency_limit IS NULL OR concurrency_limit BETWEEN 1 AND 1024)
    , CONSTRAINT ck_definitions_concurrency_limit_override CHECK (concurrency_limit_override IS NULL OR concurrency_limit_override BETWEEN 1 AND 1024)
    , CONSTRAINT ck_definitions_execution_timeout CHECK (execution_timeout_seconds BETWEEN 1 AND 2147483)
    , CONSTRAINT ck_definitions_execution_timeout_override CHECK (execution_timeout_seconds_override IS NULL OR execution_timeout_seconds_override BETWEEN 1 AND 2147483)
    , CONSTRAINT ck_definitions_deadline CHECK (deadline_seconds >= 0)
    , CONSTRAINT ck_definitions_deadline_override CHECK (deadline_seconds_override IS NULL OR deadline_seconds_override >= 0)
    , CONSTRAINT ck_definitions_retention CHECK (retention_seconds >= 0)
    , CONSTRAINT ck_definitions_retention_override CHECK (retention_seconds_override IS NULL OR retention_seconds_override >= 0)
    , CONSTRAINT ck_definitions_default_input_pair CHECK ((default_input_format_id = 0 AND default_input IS NULL) OR (default_input_format_id <> 0 AND default_input IS NOT NULL))
);
CREATE UNIQUE INDEX ux_definitions_namespace_name ON {{schema}}.definitions (namespace_id, definition_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- deployments
IF OBJECT_ID(N'{{schema}}.deployments', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.deployments (
    namespace_id int NOT NULL,
    deployment_version varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_deployments_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL
    , CONSTRAINT pk_deployments PRIMARY KEY (namespace_id, deployment_version) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
);
END
GO

-- events
IF OBJECT_ID(N'{{schema}}.events', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.events (
    event_id bigint IDENTITY(1,1) NOT NULL,
    namespace_id int NOT NULL,
    worker_id int CONSTRAINT df_events_worker_id DEFAULT 0 NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_events_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    entity_code tinyint NOT NULL,
    entity_id bigint NOT NULL,
    event_code tinyint NOT NULL,
    definition_id int NULL,
    tenant_id int NULL,
    lineage_root_job_id bigint NULL,
    execution_number bigint NULL,
    duration_ms int NULL,
    wait_ms int NULL,
    event_message nvarchar(512) NULL,
    actor nvarchar(128) NULL,
    details_format_id tinyint CONSTRAINT df_events_details_format_id DEFAULT 0 NOT NULL,
    details varbinary(max) NULL
    , CONSTRAINT pk_events PRIMARY KEY (namespace_id, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_events_details_pair CHECK ((details_format_id = 0 AND details IS NULL) OR (details_format_id <> 0 AND details IS NOT NULL))
    , CONSTRAINT ck_events_job_lineage CHECK (entity_code <> 4 OR lineage_root_job_id IS NOT NULL)
    , CONSTRAINT ck_events_attempt_execution CHECK (entity_code <> 4 OR event_code NOT IN (9, 10, 11, 13) OR execution_number IS NOT NULL)
);
ALTER TABLE {{schema}}.events SET (LOCK_ESCALATION = DISABLE);
CREATE INDEX ix_events_alertable_failures ON {{schema}}.events (namespace_id, created_at_utc, execution_number, event_id) WHERE entity_code = 4 AND event_code IN (9, 10, 13) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_events_alertable_successes ON {{schema}}.events (namespace_id, created_at_utc, execution_number, event_id) WHERE entity_code = 4 AND event_code = 11 AND execution_number > 1 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_events_namespace_timeline ON {{schema}}.events (namespace_id, event_code, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_events_entity_timeline ON {{schema}}.events (entity_code, entity_id, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_events_duration ON {{schema}}.events (namespace_id, definition_id, created_at_utc) INCLUDE (event_code, duration_ms, wait_ms) WHERE event_code IN (9, 11, 13) AND duration_ms IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- jobs
IF OBJECT_ID(N'{{schema}}.jobs_job_id_seq', N'SO') IS NULL
    CREATE SEQUENCE {{schema}}.jobs_job_id_seq AS bigint START WITH 1 MINVALUE 1 MAXVALUE 99999999999999 CACHE 1000;
GO
IF OBJECT_ID(N'{{schema}}.jobs', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.jobs (
    job_id bigint CONSTRAINT df_jobs_job_id DEFAULT ((@@SPID & 63) * CAST(100000000000000 AS bigint) + NEXT VALUE FOR {{schema}}.jobs_job_id_seq) NOT NULL,
    job_ref uniqueidentifier NOT NULL,
    job_kind_code tinyint NOT NULL,
    namespace_id int NOT NULL,
    definition_id int NOT NULL,
    lineage_root_job_id bigint NULL,
    parent_job_id bigint NULL,
    tenant_id int NULL,
    schedule_id int NULL,
    idempotency_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    correlation_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    concurrency_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    input_format_id tinyint NOT NULL,
    input varbinary(max) NULL,
    event_recording_code tinyint NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_jobs_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL
    , CONSTRAINT pk_jobs PRIMARY KEY (job_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF)
    , CONSTRAINT ck_jobs_input_pair CHECK ((input_format_id = 0 AND input IS NULL) OR (input_format_id <> 0 AND input IS NOT NULL))
    , CONSTRAINT ck_jobs_lineage_pair CHECK ((parent_job_id IS NULL AND lineage_root_job_id IS NULL) OR (parent_job_id IS NOT NULL AND lineage_root_job_id IS NOT NULL))
    , CONSTRAINT ck_jobs_occurrence_schedule CHECK ((job_kind_code = 30 AND schedule_id IS NOT NULL) OR (job_kind_code <> 30 AND schedule_id IS NULL))
);
ALTER TABLE {{schema}}.jobs SET (LOCK_ESCALATION = DISABLE);
CREATE INDEX ix_jobs_parent ON {{schema}}.jobs (parent_job_id) WHERE parent_job_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_namespace_created ON {{schema}}.jobs (namespace_id, created_at_utc, job_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_correlation_key ON {{schema}}.jobs (correlation_key, created_at_utc, job_id) WHERE correlation_key IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_jobs_ref ON {{schema}}.jobs (job_ref) WITH (FILLFACTOR = 80, OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_jobs_idempotency_key_root ON {{schema}}.jobs (namespace_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_jobs_idempotency_key_child ON {{schema}}.jobs (parent_job_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_jobs_slot ON {{schema}}.jobs (definition_id) WHERE job_kind_code = 20 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
END
GO

-- alerts
IF OBJECT_ID(N'{{schema}}.alerts', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.alerts (
    alert_id bigint IDENTITY(1,1) NOT NULL,
    alert_ref uniqueidentifier NOT NULL,
    namespace_id int NOT NULL,
    job_id bigint NULL,
    job_ref uniqueidentifier NULL,
    alert_severity_code tinyint NOT NULL,
    alert_kind_code tinyint NOT NULL,
    title nvarchar(512) NOT NULL,
    alert_message nvarchar(512) NOT NULL,
    channel_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    deduplication_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    occurrence_count int NOT NULL,
    last_projected_execution_number bigint NULL,
    resolved_at_utc datetime2(3) NULL,
    acknowledged_at_utc datetime2(3) NULL,
    delivery_status_code tinyint NOT NULL,
    retry_count int NOT NULL,
    retry_after_utc datetime2(3) NULL,
    created_at_utc datetime2(3) CONSTRAINT df_alerts_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_alerts_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_alerts_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_alerts PRIMARY KEY (alert_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_alerts_job_ref_pair CHECK ((job_id IS NULL AND job_ref IS NULL) OR (job_id IS NOT NULL AND job_ref IS NOT NULL))
    , CONSTRAINT ck_alerts_occurrence_count CHECK (occurrence_count >= 1)
    , CONSTRAINT fk_alerts_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}.jobs (job_id)
);
CREATE INDEX ix_alerts_deduplication_key_identity ON {{schema}}.alerts (namespace_id, deduplication_key) WHERE deduplication_key IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_alerts_delivery_due ON {{schema}}.alerts (namespace_id, delivery_status_code, retry_after_utc, alert_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_alerts_namespace_created ON {{schema}}.alerts (namespace_id, created_at_utc DESC, alert_id DESC) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_alerts_namespace_unresolved ON {{schema}}.alerts (namespace_id, created_at_utc DESC, alert_id DESC) WHERE resolved_at_utc IS NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_alerts_job ON {{schema}}.alerts (job_id, alert_id) WHERE job_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE UNIQUE INDEX ux_alerts_ref ON {{schema}}.alerts (alert_ref) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE UNIQUE INDEX ux_alerts_deduplication_key ON {{schema}}.alerts (namespace_id, deduplication_key) WHERE deduplication_key IS NOT NULL AND resolved_at_utc IS NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- lanes
IF OBJECT_ID(N'{{schema}}.lanes', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.lanes (
    lane_id bigint IDENTITY(1,1) NOT NULL,
    namespace_id int NOT NULL,
    lane_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    last_position bigint CONSTRAINT df_lanes_last_position DEFAULT 0 NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_lanes_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL
    , CONSTRAINT pk_lanes PRIMARY KEY (lane_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF)
    , CONSTRAINT ck_lanes_last_position CHECK (last_position >= 0)
);
CREATE INDEX ix_lanes_namespace ON {{schema}}.lanes (namespace_id, lane_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_lanes_namespace_name ON {{schema}}.lanes (namespace_id, lane_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
END
GO

-- jobs_state
IF OBJECT_ID(N'{{schema}}.jobs_state', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.jobs_state (
    job_id bigint NOT NULL,
    namespace_id int NOT NULL,
    lane_id bigint NULL,
    lane_position bigint NULL,
    job_status_code tinyint NOT NULL,
    job_priority_code tinyint NOT NULL,
    next_run_at_utc datetime2(3) NULL,
    execution_number bigint NOT NULL,
    failure_count int NOT NULL,
    leased_by_worker_id int NULL,
    lease_expires_at_utc datetime2(3) NULL,
    retention_until_utc datetime2(0) NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_jobs_state_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    result_format_id tinyint CONSTRAINT df_jobs_state_result_format_id DEFAULT 0 NOT NULL,
    result varbinary(max) NULL,
    version bigint CONSTRAINT df_jobs_state_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_jobs_state PRIMARY KEY (job_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF)
    , CONSTRAINT ck_jobs_state_blocked_lane CHECK (job_status_code <> 15 OR lane_id IS NOT NULL)
    , CONSTRAINT ck_jobs_state_lane_position_pair CHECK ((lane_id IS NULL AND lane_position IS NULL) OR (lane_id IS NOT NULL AND lane_position IS NOT NULL))
    , CONSTRAINT ck_jobs_state_lease_consistency CHECK ((leased_by_worker_id IS NULL AND lease_expires_at_utc IS NULL) OR (leased_by_worker_id IS NOT NULL AND lease_expires_at_utc IS NOT NULL))
    , CONSTRAINT ck_jobs_state_counters CHECK (execution_number >= 0 AND failure_count >= 0)
    , CONSTRAINT ck_jobs_state_priority_band CHECK (job_priority_code IN (10, 50, 70, 90, 100))
    , CONSTRAINT ck_jobs_state_status_lease CHECK (job_status_code = 50 OR leased_by_worker_id IS NULL)
    , CONSTRAINT ck_jobs_state_inflight_leased CHECK (job_status_code <> 50 OR leased_by_worker_id IS NOT NULL)
    , CONSTRAINT ck_jobs_state_ready_due CHECK (job_status_code <> 10 OR next_run_at_utc IS NOT NULL)
    , CONSTRAINT ck_jobs_state_blocked_due CHECK (job_status_code <> 15 OR next_run_at_utc IS NOT NULL)
    , CONSTRAINT ck_jobs_state_idle CHECK (job_status_code <> 40 OR next_run_at_utc IS NULL)
    , CONSTRAINT ck_jobs_state_result_pair CHECK ((result_format_id = 0 AND result IS NULL) OR (result_format_id <> 0 AND result IS NOT NULL))
    , CONSTRAINT ck_jobs_state_result_idle CHECK (result_format_id = 0 OR job_status_code <> 50)
    , CONSTRAINT fk_jobs_state_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}.jobs (job_id)
    , CONSTRAINT fk_jobs_state_lanes FOREIGN KEY (lane_id) REFERENCES {{schema}}.lanes (lane_id)
);
ALTER TABLE {{schema}}.jobs_state SET (LOCK_ESCALATION = DISABLE);
CREATE INDEX ix_jobs_state_claim_ready ON {{schema}}.jobs_state (namespace_id, job_priority_code DESC, next_run_at_utc, job_id, job_status_code) WHERE job_status_code IN (10, 20) AND next_run_at_utc IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_state_retention ON {{schema}}.jobs_state (namespace_id, retention_until_utc, job_id) WHERE retention_until_utc IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_state_worker_inflight ON {{schema}}.jobs_state (leased_by_worker_id, job_id) WHERE leased_by_worker_id IS NOT NULL AND job_status_code = 50 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_state_lane ON {{schema}}.jobs_state (lane_id, lane_position) WHERE lane_id IS NOT NULL AND job_status_code IN (10, 15, 20, 30, 50) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE INDEX ix_jobs_state_failed ON {{schema}}.jobs_state (namespace_id, job_id) WHERE job_status_code = 200 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
CREATE UNIQUE INDEX ux_jobs_state_lane_position ON {{schema}}.jobs_state (lane_id, lane_position) WHERE lane_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, ALLOW_PAGE_LOCKS = OFF);
END
GO

-- ledgers
IF OBJECT_ID(N'{{schema}}.ledgers', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.ledgers (
    ledger_id int CONSTRAINT df_ledgers_ledger_id DEFAULT 1 NOT NULL,
    ledger_name varchar(16) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    display_name nvarchar(128) NULL,
    description nvarchar(512) NULL,
    created_at_utc datetime2(3) CONSTRAINT df_ledgers_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL
    , CONSTRAINT pk_ledgers PRIMARY KEY (ledger_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_ledgers_single CHECK (ledger_id = 1)
);
END
GO

-- locks
IF OBJECT_ID(N'{{schema}}.locks_fence_seq', N'SO') IS NULL
    CREATE SEQUENCE {{schema}}.locks_fence_seq AS bigint START WITH 1 MINVALUE 1;
GO
IF OBJECT_ID(N'{{schema}}.locks', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.locks (
    namespace_id int NOT NULL,
    lock_kind_code tinyint NOT NULL,
    lock_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    slot bigint NOT NULL,
    job_id bigint NOT NULL,
    expires_at_utc datetime2(3) NOT NULL,
    hold_token uniqueidentifier NOT NULL,
    next_start_at_utc datetime2(3) NULL
    , CONSTRAINT pk_locks PRIMARY KEY (namespace_id, lock_kind_code, lock_key, slot) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_locks_slot CHECK (slot >= 0 AND (lock_kind_code NOT IN (10, 30) OR slot = 0))
    , CONSTRAINT ck_locks_next_start CHECK ((lock_kind_code <> 30 OR next_start_at_utc IS NOT NULL) AND (lock_kind_code NOT IN (10, 20, 40) OR next_start_at_utc IS NULL))
);
CREATE INDEX ix_locks_reclaim_expired ON {{schema}}.locks (expires_at_utc) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- namespaces
IF OBJECT_ID(N'{{schema}}.namespaces', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.namespaces (
    namespace_id int IDENTITY(1,1) NOT NULL,
    namespace_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    owner_team nvarchar(512) NULL,
    description nvarchar(512) NULL,
    namespace_status_code tinyint NOT NULL,
    deployment_version varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    recovery_due_at_utc datetime2(3) NULL,
    created_at_utc datetime2(3) CONSTRAINT df_namespaces_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_namespaces_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_namespaces_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_namespaces PRIMARY KEY (namespace_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
);
CREATE UNIQUE INDEX ux_namespaces_name ON {{schema}}.namespaces (namespace_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- Seed: reserved system namespace (namespace_id=1, 'sys') for cross-namespace audit events. Collation-neutral.
IF NOT EXISTS (SELECT 1 FROM {{schema}}.namespaces WHERE namespace_id = 1)
BEGIN
    SET IDENTITY_INSERT {{schema}}.namespaces ON;
    INSERT INTO {{schema}}.namespaces (namespace_id, namespace_name, namespace_status_code, description, created_at_utc, modified_at_utc)
    VALUES (1, N'sys', 10, N'Reserved system namespace for cross-namespace audit events.', SYSUTCDATETIME(), SYSUTCDATETIME());
    SET IDENTITY_INSERT {{schema}}.namespaces OFF;
END
GO

-- calendars
IF OBJECT_ID(N'{{schema}}.calendars', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.calendars (
    calendar_id int IDENTITY(1,1) NOT NULL,
    namespace_id int NOT NULL,
    calendar_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    version int NOT NULL,
    calendar_role_code tinyint NOT NULL,
    definition_format_id tinyint NOT NULL,
    definition varbinary(max) NOT NULL,
    content_hash varchar(64) NOT NULL,
    calendar_status_code tinyint NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_calendars_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    published_at_utc datetime2(3) NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_calendars_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL
    , CONSTRAINT pk_calendars PRIMARY KEY (calendar_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_calendars_version CHECK (version > 0)
    , CONSTRAINT fk_calendars_namespaces FOREIGN KEY (namespace_id) REFERENCES {{schema}}.namespaces (namespace_id)
);
CREATE UNIQUE INDEX ux_calendars_namespace_name_version ON {{schema}}.calendars (namespace_id, calendar_name, version) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE UNIQUE INDEX ux_calendars_current ON {{schema}}.calendars (namespace_id, calendar_name) WHERE calendar_status_code = 20 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- sequences
IF OBJECT_ID(N'{{schema}}.sequences', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.sequences (
    sequence_name varchar(64) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    last_value bigint NOT NULL
    , CONSTRAINT pk_sequences PRIMARY KEY (sequence_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
);
END
GO

-- steps
IF OBJECT_ID(N'{{schema}}.steps', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.steps (
    job_id bigint NOT NULL,
    step_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    step_status_code tinyint NOT NULL,
    failure_message nvarchar(512) NULL,
    result_format_id tinyint NOT NULL,
    result varbinary(max) NULL,
    started_execution_number bigint NULL,
    recorded_execution_number bigint NULL,
    created_at_utc datetime2(3) CONSTRAINT df_steps_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_steps_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_steps_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_steps PRIMARY KEY (job_id, step_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_steps_result_pair CHECK ((result_format_id = 0 AND result IS NULL) OR (result_format_id <> 0 AND result IS NOT NULL))
    , CONSTRAINT ck_steps_result_succeeded CHECK (result_format_id = 0 OR step_status_code = 100)
    , CONSTRAINT ck_steps_recorded_execution CHECK (step_status_code <> 10 OR recorded_execution_number IS NULL)
);
ALTER TABLE {{schema}}.steps SET (LOCK_ESCALATION = DISABLE);
END
GO

-- tags
IF OBJECT_ID(N'{{schema}}.tags', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.tags (
    entity_code tinyint NOT NULL,
    entity_id bigint NOT NULL,
    tag_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    tag_value nvarchar(128) NULL,
    tag_value_search nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL
    , CONSTRAINT pk_tags PRIMARY KEY (entity_code, entity_id, tag_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_tags_entity_id CHECK (entity_id > 0)
    , CONSTRAINT ck_tags_value_search CHECK ((tag_value IS NULL AND tag_value_search IS NULL) OR (tag_value IS NOT NULL AND tag_value_search IS NOT NULL))
);
END
GO

-- tenants
IF OBJECT_ID(N'{{schema}}.tenants', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.tenants (
    tenant_id int IDENTITY(1,1) NOT NULL,
    tenant_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    tenant_status_code tinyint NOT NULL,
    display_name nvarchar(128) NULL,
    description nvarchar(512) NULL,
    created_at_utc datetime2(3) CONSTRAINT df_tenants_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_tenants_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_tenants_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_tenants PRIMARY KEY (tenant_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
);
CREATE UNIQUE INDEX ux_tenants_name ON {{schema}}.tenants (tenant_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- schedules
IF OBJECT_ID(N'{{schema}}.schedules', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.schedules (
    schedule_id int IDENTITY(1,1) NOT NULL,
    namespace_id int NOT NULL,
    job_id bigint NULL,
    definition_id int NOT NULL,
    schedule_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    schedule_origin_code tinyint CONSTRAINT df_schedules_schedule_origin_code DEFAULT 10 NOT NULL,
    expression varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    time_zone_id varchar(128) NOT NULL,
    expression_kind_code tinyint NOT NULL,
    misfire_strategy_code tinyint NOT NULL,
    interval_anchor_at_utc datetime2(3) NULL,
    timing_fingerprint varchar(64) NOT NULL,
    max_outstanding int NOT NULL,
    full_behavior_code tinyint NOT NULL,
    expire_after_seconds int NULL,
    expire_action_code tinyint NULL,
    availability_calendar_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    start_at_utc datetime2(3) NULL,
    end_before_utc datetime2(3) NULL,
    tenant_id int NULL,
    input_format_id tinyint NULL,
    input varbinary(max) NULL,
    schedule_status_code tinyint NOT NULL,
    paused_until_utc datetime2(3) NULL,
    description nvarchar(512) NULL,
    pause_message nvarchar(512) NULL,
    created_at_utc datetime2(3) CONSTRAINT df_schedules_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_schedules_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_schedules_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_schedules PRIMARY KEY (schedule_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_schedules_paused_pair CHECK (schedule_status_code = 30 OR paused_until_utc IS NULL)
    , CONSTRAINT ck_schedules_max_outstanding CHECK (max_outstanding >= 1)
    , CONSTRAINT ck_schedules_expire_pair CHECK ((expire_after_seconds IS NULL AND expire_action_code IS NULL) OR (expire_after_seconds IS NOT NULL AND expire_action_code IS NOT NULL))
    , CONSTRAINT ck_schedules_expire_after CHECK (expire_after_seconds IS NULL OR expire_after_seconds > 0)
    , CONSTRAINT ck_schedules_bounds CHECK (start_at_utc IS NULL OR end_before_utc IS NULL OR start_at_utc < end_before_utc)
    , CONSTRAINT ck_schedules_input_pair CHECK ((input_format_id IS NULL AND input IS NULL) OR (input_format_id = 0 AND input IS NULL) OR (input_format_id IS NOT NULL AND input_format_id <> 0 AND input IS NOT NULL))
    , CONSTRAINT ck_schedules_dynamic_payload CHECK (job_id IS NULL OR (tenant_id IS NULL AND input_format_id IS NULL))
    , CONSTRAINT fk_schedules_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}.jobs (job_id)
    , CONSTRAINT fk_schedules_definitions FOREIGN KEY (definition_id) REFERENCES {{schema}}.definitions (definition_id)
    , CONSTRAINT fk_schedules_tenants FOREIGN KEY (tenant_id) REFERENCES {{schema}}.tenants (tenant_id)
);
CREATE INDEX ix_schedules_job ON {{schema}}.schedules (job_id, schedule_id) WHERE job_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_schedules_tenant ON {{schema}}.schedules (tenant_id, namespace_id, schedule_id) WHERE tenant_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE UNIQUE INDEX ux_schedules_definition_name ON {{schema}}.schedules (definition_id, schedule_name) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- schedules_state
IF OBJECT_ID(N'{{schema}}.schedules_state', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.schedules_state (
    schedule_id int NOT NULL,
    namespace_id int NOT NULL,
    next_occurrence_at_utc datetime2(3) NULL,
    next_evaluation_at_utc datetime2(3) NULL,
    evaluation_status_code tinyint NOT NULL,
    outstanding_count int CONSTRAINT df_schedules_state_outstanding_count DEFAULT 0 NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_schedules_state_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_schedules_state_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_schedules_state PRIMARY KEY (schedule_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_schedules_state_outstanding_count CHECK (outstanding_count >= 0)
    , CONSTRAINT fk_schedules_state_schedules FOREIGN KEY (schedule_id) REFERENCES {{schema}}.schedules (schedule_id)
);
CREATE INDEX ix_schedules_state_namespace_next ON {{schema}}.schedules_state (namespace_id, next_occurrence_at_utc, schedule_id) WHERE next_occurrence_at_utc IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_schedules_state_due ON {{schema}}.schedules_state (namespace_id, next_evaluation_at_utc, schedule_id) WHERE next_evaluation_at_utc IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- workers
IF OBJECT_ID(N'{{schema}}.workers', N'U') IS NULL
BEGIN
CREATE TABLE {{schema}}.workers (
    worker_id int IDENTITY(1,1) NOT NULL,
    worker_ref uniqueidentifier NOT NULL,
    namespace_id int NOT NULL,
    worker_status_code tinyint NOT NULL,
    deployment_version varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    host_name nvarchar(256) NOT NULL,
    engine_version varchar(128) NULL,
    dotnet_version varchar(64) NULL,
    process_id int NULL,
    max_concurrent_executors int NOT NULL,
    last_seen_at_utc datetime2(3) NOT NULL,
    expires_at_utc datetime2(3) NOT NULL,
    created_at_utc datetime2(3) CONSTRAINT df_workers_created_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    modified_at_utc datetime2(3) CONSTRAINT df_workers_modified_at_utc DEFAULT SYSUTCDATETIME() NOT NULL,
    version bigint CONSTRAINT df_workers_version DEFAULT 0 NOT NULL
    , CONSTRAINT pk_workers PRIMARY KEY (worker_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)
    , CONSTRAINT ck_workers_max_concurrent_executors CHECK (max_concurrent_executors > 0)
    , CONSTRAINT fk_workers_namespaces FOREIGN KEY (namespace_id) REFERENCES {{schema}}.namespaces (namespace_id)
);
CREATE INDEX ix_workers_namespace_status_last_seen ON {{schema}}.workers (namespace_id, worker_status_code, last_seen_at_utc) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_workers_status_last_seen ON {{schema}}.workers (worker_status_code, last_seen_at_utc) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE INDEX ix_workers_namespace_last_seen ON {{schema}}.workers (namespace_id, last_seen_at_utc DESC, worker_id DESC) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
CREATE UNIQUE INDEX ux_workers_ref ON {{schema}}.workers (worker_ref) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);
END
GO

-- TVP table types used by hot-path routines + their batched parameters.

-- Per-row enqueue batch: one row per Job to enqueue (1..5000 per call).
-- Consumed by acta.enqueue_jobs's @p_batch sproc parameter.
IF TYPE_ID(N'{{schema}}.enqueue_jobs') IS NULL
EXEC(N'CREATE TYPE {{schema}}.enqueue_jobs AS TABLE (
    ordinal                    INT              NOT NULL,
    job_ref                    UNIQUEIDENTIFIER NOT NULL,
    namespace_name             VARCHAR(128)     COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    job_name                   VARCHAR(128)     COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    idempotency_key            NVARCHAR(128)    COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    correlation_key            NVARCHAR(128)    COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    job_priority_code_override TINYINT          NULL,
    input_format_id            TINYINT          NOT NULL,
    input                      VARBINARY(MAX)   NULL,
    concurrency_key            NVARCHAR(128)    COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    next_run_at_utc            DATETIME2(3)     NULL,
    delay_seconds              INT              NULL,
    parent_job_id              BIGINT           NULL,
    tenant_name                VARCHAR(128)     COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    tenant_override            BIT              NOT NULL,
    lane_name                  VARCHAR(128)     COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    PRIMARY KEY (ordinal)
);');
GO

-- Per-tag enqueue batch: zero-or-more rows per Job, joined to the main batch by ordinal.
-- Consumed by the @p_tags sproc parameter of acta.enqueue_jobs and acta.enqueue_job.
IF TYPE_ID(N'{{schema}}.enqueue_tags') IS NULL
EXEC(N'CREATE TYPE {{schema}}.enqueue_tags AS TABLE (
    ordinal          INT           NOT NULL,
    tag_name         VARCHAR(128)  COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    tag_value        NVARCHAR(128) NULL,
    tag_value_search NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    PRIMARY KEY (ordinal, tag_name)
);');
GO

-- Per-completion batch: one row per completion by one worker, whose id is a scalar.
-- Consumed by acta.complete_executions's @p_batch sproc parameter, which joins it by its key.
IF TYPE_ID(N'{{schema}}.complete_executions') IS NULL
EXEC(N'CREATE TYPE {{schema}}.complete_executions AS TABLE (
    job_id                   BIGINT         NOT NULL,
    execution_number         BIGINT         NOT NULL,
    succeeded                BIT            NOT NULL,
    result_format_id         TINYINT        NOT NULL,
    result                   VARBINARY(MAX) NULL,
    event_code               TINYINT        NOT NULL,
    reason                   VARCHAR(64)    NULL,
    reason_facts             VARCHAR(300)   NULL,
    event_message            NVARCHAR(512)  NULL,
    duration_ms              INT            NULL,
    wait_ms                  INT            NULL,
    failure_count            INT            NULL,
    retention_seconds        INT            NULL,
    reschedule_event_code    TINYINT        NULL,
    reschedule_delay_seconds INT            NULL,
    reschedule_resume_at_utc DATETIME2(3)   NULL,
    wait_signal_name         VARCHAR(128)   COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    handler_job_status_code  TINYINT        NULL,
    final_job_status_code    TINYINT        NULL,
    job_next_run_at_utc      DATETIME2(3)   NULL,
    definition_id            INT            NOT NULL,
    tenant_id                INT            NULL,
    event_recording_code     TINYINT        NOT NULL,
    alerts_enabled           BIT            NOT NULL,
    PRIMARY KEY (job_id, execution_number)
);');
GO

-- Per-definition registration batch: one row per [Job] descriptor under a single namespace.
-- Consumed by acta.register_definitions's @p_definitions sproc parameter (one round trip per
-- worker regardless of definition count). definition_name is the per-namespace natural key.
IF TYPE_ID(N'{{schema}}.register_definitions') IS NULL
EXEC(N'CREATE TYPE {{schema}}.register_definitions AS TABLE (
    definition_name                      VARCHAR(128)  COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    job_priority_code                    TINYINT       NOT NULL,
    max_attempts                         INT           NOT NULL,
    concurrency_limit                    INT           NULL,
    rate_limit                           VARCHAR(16)   NULL,
    rate_name                            VARCHAR(128)  COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    backoff                              NVARCHAR(64)  NOT NULL,
    execution_timeout_seconds            INT           NOT NULL,
    deadline_seconds                     INT           NOT NULL,
    deadline_behavior_code               TINYINT       NOT NULL,
    retention_seconds                    INT           NOT NULL,
    input_type_name                      NVARCHAR(512) NOT NULL,
    result_type_name                     NVARCHAR(512) NULL,
    input_format_id                      TINYINT       NOT NULL,
    input_format_name                    VARCHAR(128)  NOT NULL,
    result_format_id                     TINYINT       NOT NULL,
    result_format_name                   VARCHAR(128)  NOT NULL,
    event_recording_code                 TINYINT       NOT NULL,
    alert_profile_code                   TINYINT       NOT NULL,
    firing_failure_policy_code           TINYINT       NOT NULL,
    scheduled_delivery_code              TINYINT       NOT NULL,
    alert_channel_name                  VARCHAR(128)  COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    runbook_url                          VARCHAR(512)  NULL,
    display_name                         NVARCHAR(128) NULL,
    description                          NVARCHAR(512) NULL,
    definition_hash                      VARCHAR(128)  NOT NULL,
    tenant_requirement_code              TINYINT       NOT NULL,
    lane_name                            VARCHAR(128)  COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    default_input_format_id              TINYINT       NOT NULL,
    default_input                        VARBINARY(MAX) NULL,
    manifest                             NVARCHAR(MAX) NOT NULL,
    input_template_json                  NVARCHAR(MAX) NULL,
    PRIMARY KEY (definition_name)
);');
GO

-- Per-definition recurring slot batch: one row per definition reconciled in a single
-- acta.register_schedules call (all definitions share one namespace, passed as a scalar).
IF TYPE_ID(N'{{schema}}.register_slots') IS NULL
EXEC(N'CREATE TYPE {{schema}}.register_slots AS TABLE (
    definition_id    INT              NOT NULL PRIMARY KEY,
    job_ref              UNIQUEIDENTIFIER NOT NULL,
    input_format_id      TINYINT        NOT NULL,
    input                VARBINARY(MAX) NULL,
    scheduled_delivery_code TINYINT     NOT NULL
);');
GO

-- All definitions' reconciled schedules for one acta.register_schedules call, tagged with
-- definition_id so each schedule links to its definition's slot. next_occurrence_at_utc is the
-- C#-computed cursor; description is the declared one.
IF TYPE_ID(N'{{schema}}.register_schedules') IS NULL
EXEC(N'CREATE TYPE {{schema}}.register_schedules AS TABLE (
    definition_id                 INT          NOT NULL,
    schedule_name                 VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    expression                    VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
    time_zone_id                  VARCHAR(128) NOT NULL,
    expression_kind_code          TINYINT      NOT NULL,
    misfire_strategy_code         TINYINT      NOT NULL,
    next_occurrence_at_utc        DATETIME2(3) NULL,
    description                   NVARCHAR(512) NULL,
    interval_anchor_at_utc        DATETIME2(3) NULL,
    timing_fingerprint            VARCHAR(64)  NOT NULL,
    max_outstanding               INT          NOT NULL,
    full_behavior_code            TINYINT      NOT NULL,
    expire_after_seconds          INT          NULL,
    expire_action_code            TINYINT      NULL,
    availability_calendar_name    VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
    start_at_utc                  DATETIME2(3) NULL,
    end_before_utc                DATETIME2(3) NULL,
    PRIMARY KEY (definition_id, schedule_name)
);');
GO

CREATE OR ALTER PROCEDURE {{schema}}.access_job_checkpoint
    @p_action SMALLINT,
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_value_format_id TINYINT,
    @p_value VARBINARY(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        IF
            @p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */)
            AND (@p_value_format_id = 0 /* JobPayloadFormat.None */ OR @p_value IS NULL)
            THROW 50002, 'Variable payload must use a non-zero format id and non-NULL value.', 1;

        /* A write lands only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* SQL Server update-locks that row to the commit, which also serializes the writers of one checkpoint ("Step,
           checkpoint and rate locks"). Reads take no lock. */
        IF @p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */, 50 /* AccessJobCheckpointAction.Delete */)
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
                    WHERE
                        r.job_id = @p_job_id
                        AND r.job_status_code = 50 /* JobStatus.Executing */
                        AND r.execution_number = @p_execution_number
                        AND r.leased_by_worker_id = @p_leased_by_worker_id
                )
                    THROW 50012, 'ACTA:EXECUTION_FENCED:access_job_checkpoint: the job is no longer executing this attempt.', 1;
            END

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @row TABLE (
            found INT NOT NULL,
            value_format_id TINYINT NULL,
            value VARBINARY(MAX) NULL,
            version BIGINT NULL
        );

        IF @p_action = 10 /* AccessJobCheckpointAction.Set */
            BEGIN

                UPDATE jv
                SET
                    value_format_id = @p_value_format_id,
                    value = @p_value,
                    execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                FROM {{schema}}.checkpoints AS jv WITH (UPDLOCK)
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name,
                            value_format_id, value, execution_number,
                            created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name,
                            @p_value_format_id, @p_value, @p_execution_number,
                            @now, @now, 0
                        );
                    END

                INSERT INTO @row (found, value_format_id, value, version) VALUES (1, NULL, NULL, NULL);
            END
        ELSE IF @p_action = 20 /* AccessJobCheckpointAction.Get */
            BEGIN
                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    1,
                    jv.value_format_id,
                    jv.value,
                    jv.version
                FROM {{schema}}.checkpoints AS jv
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO @row (found, value_format_id, value, version) VALUES (0, NULL, NULL, NULL);
                    END
            END
        ELSE IF @p_action = 30 /* AccessJobCheckpointAction.GetOrSet */
            BEGIN

                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    1,
                    jv.value_format_id,
                    jv.value,
                    jv.version
                FROM {{schema}}.checkpoints AS jv WITH (UPDLOCK)
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name,
                            value_format_id, value, execution_number,
                            created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name,
                            @p_value_format_id, @p_value, @p_execution_number,
                            @now, @now, 0
                        );

                        INSERT INTO @row (found, value_format_id, value, version)
                        VALUES (1, @p_value_format_id, @p_value, 0);
                    END

            END
        ELSE IF @p_action = 40 /* AccessJobCheckpointAction.Exists */
            BEGIN
                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    CASE WHEN EXISTS (
                        SELECT 1
                        FROM {{schema}}.checkpoints AS jv
                        WHERE
                            jv.job_id = @p_job_id
                            AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                            AND jv.checkpoint_name = @p_checkpoint_name
                    ) THEN 1 ELSE 0 END,
                    NULL,
                    NULL,
                    NULL;
            END
        ELSE IF @p_action = 50 /* AccessJobCheckpointAction.Delete */
            BEGIN
                DELETE FROM {{schema}}.checkpoints
                WHERE
                    job_id = @p_job_id
                    AND checkpoint_kind_code = @p_checkpoint_kind_code
                    AND checkpoint_name = @p_checkpoint_name;

                INSERT INTO @row (found, value_format_id, value, version)
                VALUES (CASE WHEN @@ROWCOUNT > 0 THEN 1 ELSE 0 END, NULL, NULL, NULL);
            END
        ELSE
            BEGIN
                THROW 50002, 'access_job_checkpoint received an unknown action.', 1;
            END

        SELECT
            found,
            value_format_id,
            value,
            version
        FROM @row;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE {{schema}}.arm_or_consume_job_sleep_timer
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_checkpoint_name VARCHAR(128),
    @p_delay_seconds INT = NULL,
    @p_resume_at_utc DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @due DATETIME2(3) = COALESCE(@p_resume_at_utc, DATEADD(SECOND, @p_delay_seconds, @now));
        DECLARE @outcome SMALLINT;
        DECLARE @result_due DATETIME2(3) = NULL;
        DECLARE @existing_state TINYINT;
        DECLARE @existing_due DATETIME2(3);
        DECLARE @lock_id BIGINT;

        /* The timer changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* The locked row is also the timer's job-level mutex. */
        SELECT @lock_id = job_id
        FROM {{schema}}.jobs_state WITH (UPDLOCK, ROWLOCK)
        WHERE
            job_id = @p_job_id
            AND job_status_code = 50 /* JobStatus.Executing */
            AND execution_number = @p_execution_number
            AND leased_by_worker_id = @p_leased_by_worker_id;

        IF @lock_id IS NULL
            THROW 50012, 'ACTA:EXECUTION_FENCED:arm_or_consume_job_sleep_timer: the job is no longer executing this attempt.', 1;

        SELECT
            @existing_state = checkpoint_status_code,
            @existing_due = due_at_utc
        FROM {{schema}}.checkpoints
        WHERE
            job_id = @p_job_id
            AND checkpoint_kind_code = 30 /* CheckpointKind.Timer */
            AND checkpoint_name = @p_checkpoint_name;

        IF @existing_state = 10 /* CheckpointStatus.Pending */ AND @existing_due > @now
            BEGIN

                SET @outcome = 1 /* ArmOrConsumeJobSleepTimerOutcomeCode.Suspend */;
                SET @result_due = @existing_due;
            END
        ELSE IF @existing_state = 10 /* CheckpointStatus.Pending */
            BEGIN

                UPDATE {{schema}}.checkpoints
                SET
                    checkpoint_status_code = 120 /* CheckpointStatus.Consumed */,
                    execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND checkpoint_kind_code = 30 /* CheckpointKind.Timer */ AND checkpoint_name = @p_checkpoint_name;

                -- Only the worker still executing may clear the instant. A reclaimed row is Ready again on an instant the
                -- reclaim owns, and ck_jobs_state_ready_due requires a Ready row to keep one.
                UPDATE {{schema}}.jobs_state
                SET
                    next_run_at_utc = NULL,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND job_status_code = 50 /* JobStatus.Executing */;

                SET @outcome = 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */;
            END
        ELSE IF @existing_state IS NOT NULL
            BEGIN

                SET @outcome = 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */;
            END
        ELSE IF @due <= @now
            BEGIN

                SET @outcome = 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */;
            END
        ELSE IF
            EXISTS (
                SELECT 1 FROM {{schema}}.checkpoints
                WHERE
                    job_id = @p_job_id AND checkpoint_kind_code = 30 /* CheckpointKind.Timer */ AND checkpoint_status_code = 10
            /* CheckpointStatus.Pending */
            )
            BEGIN
                SET @outcome = 3 /* ArmOrConsumeJobSleepTimerOutcomeCode.Reject */;
            END
        ELSE
            BEGIN
                INSERT INTO {{schema}}.checkpoints (
                    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, due_at_utc, execution_number,
                    created_at_utc, modified_at_utc, version
                )
                VALUES (
                    @p_job_id, 30 /* CheckpointKind.Timer */, @p_checkpoint_name, 10 /* CheckpointStatus.Pending */, @due,
                    @p_execution_number, @now, @now, 0
                );

                SET @outcome = 1 /* ArmOrConsumeJobSleepTimerOutcomeCode.Suspend */;
                SET @result_due = @due;
            END

        SELECT
            @outcome AS outcome_code,
            @result_due AS due_at_utc;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE {{schema}}.claim_jobs
    @p_namespace_id INT,
    @p_leased_by_worker_id INT,
    @p_claim_limit INT,
    @p_lease_ttl_seconds INT,
    @p_excluded_definition_ids NVARCHAR(MAX) = NULL,
    @p_claim_from_utc DATETIME2(3) = NULL,
    @p_claim_from_priority TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @lease_expires DATETIME2(3) = DATEADD(SECOND, @p_lease_ttl_seconds, @now);
        -- SQL Server compares dueness at the column's DATETIME2(3) precision: enqueue rounds next_run_at_utc up to 0.5
        -- ms into the future, so a full-precision @now can transiently see a just-enqueued row as not yet due. Rounding
        -- is monotonic, so the same-precision comparison never can.
        DECLARE @due_now DATETIME2(3) = @now;
        DECLARE @claim_from DATETIME2(3) = ISNULL(@p_claim_from_utc, CAST('0001-01-01' AS DATETIME2(3)));
        /* The watermark's band ends the scan: the claim before this one never reached a band below it
           (docs/sql-internals.md, "Claim watermark"). NULL seeks every band. */
        /* On SQL Server each branch tests it against variables alone, a startup filter, so a band below it never seeks. */
        DECLARE @lowest_band TINYINT = ISNULL(@p_claim_from_priority, 0);

        /* Rolling-deploy exclusion: the definitions this worker already bounced for want of a handler. A healthy fleet
           has none, and a healthy claim never reaches the jobs lookup. */
        /* SQL Server takes them as JSON array text, expanded once here so neither the claim nor the horizon pays for
           OPENJSON per row, and counted via @@ROWCOUNT so the empty set short-circuits. */
        DECLARE @excluded TABLE (definition_id INT NOT NULL PRIMARY KEY);
        DECLARE @excluded_count INT = 0;
        IF @p_excluded_definition_ids IS NOT NULL
            BEGIN
                INSERT INTO @excluded (definition_id)
                SELECT CAST(value AS INT) FROM OPENJSON(@p_excluded_definition_ids);
                SET @excluded_count = @@ROWCOUNT;
            END;

        /* SQL Server takes no claim lock: READPAST passes the rows another claim holds, and a turn only made its
           sessions queue. */
        DECLARE @candidates TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE
            @band_realtime TINYINT = 100 /* JobPriority.Realtime */,
            @band_critical TINYINT = 90 /* JobPriority.Critical */,
            @band_high TINYINT = 70 /* JobPriority.High */,
            @band_normal TINYINT = 50 /* JobPriority.Normal */,
            @band_bulk TINYINT = 10 /* JobPriority.Bulk */;

        /* Pure claim-index scan on ix_jobs_state_claim_ready via the denormalized namespace; concurrency-key admission
           is executor-owned (lock store) after the start CAS, and the one jobs lookup is the exclusion below. */
        /* The scan seeks each band, leaves it at its first row not yet due, and returns priority order without a sort. */
        /* SQL Server seeks each band in a TOP of its own, joined by UNION ALL in descending priority order: under MAXDOP
           1, Concatenation + outer TOP pulls bands lazily and stops as soon as @p_claim_limit rows are locked. */
        INSERT INTO @candidates (job_id)
        SELECT TOP (@p_claim_limit) c.job_id
        FROM (
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_realtime
                    AND @band_realtime >= @lowest_band
                    /* ix_jobs_state_claim_ready's filter restated whole: a partial index is matched only against top-level
                       AND-terms. Ready always carries its due instant (ck_jobs_state_ready_due); a Suspended NULL never comes due. */
                    /* On SQL Server each band's branch restates it. */
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    -- The worker's watermark starts each band's scan past the dead entries earlier claims left at its head
                    -- (docs/sql-internals.md, "Claim watermark"); NULL scans from the head.
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b100
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_critical
                    AND @band_critical >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b90
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_high
                    AND @band_high >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b70
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_normal
                    AND @band_normal >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b50
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_bulk
                    AND @band_bulk >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b10
        ) c
        OPTION (MAXDOP 1);

        DECLARE @candidate_count INT = @@ROWCOUNT;

        -- SQL Server holds only the updated scalar state columns in tempdb and streams jobs.input directly from jobs
        -- below.
        DECLARE @updated TABLE (
            job_id BIGINT NOT NULL PRIMARY KEY,
            lane_id BIGINT NULL,
            job_priority_code TINYINT NOT NULL,
            next_run_at_utc DATETIME2(3) NULL,
            execution_number BIGINT NOT NULL,
            failure_count INT NOT NULL
        );
        DECLARE @claimed_count INT = 0;

        IF @candidate_count > 0
            BEGIN
                UPDATE r
                SET
                    job_status_code = 50 /* JobStatus.Executing */,
                    execution_number = r.execution_number + 1,
                    leased_by_worker_id = @p_leased_by_worker_id,
                    lease_expires_at_utc = @lease_expires,
                    result_format_id = 0 /* JobPayloadFormat.None */,
                    result = NULL,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id,
                    INSERTED.lane_id,
                    INSERTED.job_priority_code,
                    INSERTED.next_run_at_utc,
                    INSERTED.execution_number,
                    INSERTED.failure_count
                INTO @updated (job_id, lane_id, job_priority_code, next_run_at_utc, execution_number, failure_count)
                -- FORCESEEK keeps this update on a key seek instead of a lock-escalating scan of jobs_state. READPAST skips any
                -- candidate a concurrent verb holds instead of inverting lock order.
                FROM @candidates c
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, UPDLOCK, ROWLOCK, READPAST) ON r.job_id = c.job_id
                OPTION (FORCE ORDER, LOOP JOIN);

                SET @claimed_count = @@ROWCOUNT;
            END;

        IF @claimed_count > 0
            BEGIN
                SELECT
                    u.job_id,
                    j.job_ref,
                    j.job_kind_code,
                    j.definition_id,
                    j.parent_job_id,
                    j.tenant_id,
                    j.correlation_key,
                    j.concurrency_key,
                    j.input_format_id,
                    j.input,
                    j.event_recording_code,
                    u.lane_id,
                    u.job_priority_code,
                    u.next_run_at_utc,
                    u.execution_number,
                    u.failure_count,
                    j.created_at_utc,
                    -- The claim instant, where the wait the execution records ends.
                    @now AS db_now,
                    CAST(NULL AS DATETIME2(3)) AS next_ready_at_utc
                FROM @updated u
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = u.job_id
                ORDER BY u.job_id
                OPTION (FORCE ORDER, LOOP JOIN);
            END
        ELSE
            BEGIN
                SELECT
                    CAST(NULL AS BIGINT) AS job_id,
                    CAST(NULL AS UNIQUEIDENTIFIER) AS job_ref,
                    CAST(NULL AS TINYINT) AS job_kind_code,
                    CAST(NULL AS INT) AS definition_id,
                    CAST(NULL AS BIGINT) AS parent_job_id,
                    CAST(NULL AS INT) AS tenant_id,
                    CAST(NULL AS NVARCHAR(128)) AS correlation_key,
                    CAST(NULL AS NVARCHAR(128)) AS concurrency_key,
                    CAST(NULL AS TINYINT) AS input_format_id,
                    CAST(NULL AS VARBINARY(MAX)) AS input,
                    CAST(NULL AS TINYINT) AS event_recording_code,
                    CAST(NULL AS BIGINT) AS lane_id,
                    CAST(NULL AS TINYINT) AS job_priority_code,
                    CAST(NULL AS DATETIME2(3)) AS next_run_at_utc,
                    CAST(NULL AS BIGINT) AS execution_number,
                    CAST(NULL AS INT) AS failure_count,
                    CAST(NULL AS DATETIME2(3)) AS created_at_utc,
                    @now AS db_now,
                    /* The earliest head across the bands: each band's first index row is its earliest instant. */
                    /* On SQL Server a row another transaction holds is skipped, so an application's open enqueue never holds up an
                       idle claim. */
                    (
                        SELECT MIN(head.next_run_at_utc)
                        FROM (
                            VALUES
                                (@band_realtime),
                                (@band_critical),
                                (@band_high),
                                (@band_normal),
                                (@band_bulk)
                        ) b (job_priority_code)
                        CROSS APPLY (
                            SELECT TOP (1) r.next_run_at_utc
                            FROM {{schema}}.jobs_state r WITH (READCOMMITTEDLOCK, READPAST)
                            WHERE
                                r.namespace_id = @p_namespace_id
                                AND r.job_priority_code = b.job_priority_code
                                AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                                AND r.next_run_at_utc IS NOT NULL
                                -- Excluded rows are invisible to this worker's horizon too: a horizon at or before now is what tells the caller
                                -- to retry at the anti-spin floor, so counting rows this worker will never claim would spin it.
                                AND (
                                    @excluded_count = 0
                                    OR NOT EXISTS (
                                        SELECT 1
                                        FROM {{schema}}.jobs j
                                        WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                                    )
                                )
                            ORDER BY r.next_run_at_utc ASC
                        ) head
                    ) AS next_ready_at_utc;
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
GO

CREATE OR ALTER PROCEDURE {{schema}}.complete_executions
    @p_leased_by_worker_id INT,
    @p_batch {{schema}}.complete_executions READONLY,
    @p_plain BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @locked INT, @landed INT, @lanes BIT = 0, @children BIT = 0, @waits BIT = 0, @shapes BIT = 0, @recurring BIT = 0;
        DECLARE @rows TABLE (
            job_id BIGINT NOT NULL,
            execution_number BIGINT NOT NULL,
            lane_id BIGINT NULL,
            parent_job_id BIGINT NULL,
            job_ref UNIQUEIDENTIFIER NULL,
            -- The parent's latch on a child, lowercase as every writer of it builds it: the lock below compares names byte
            -- for byte.
            latch_name AS ('sys.child.' + LOWER(REPLACE(CONVERT(CHAR(36), job_ref), '-', '')) COLLATE Latin1_General_100_BIN2_UTF8),
            schedule_id INT NULL,
            sig_state TINYINT NULL,
            sig_due DATETIME2(3) NULL,
            PRIMARY KEY (job_id, execution_number)
        );
        DECLARE @done TABLE (
            job_id BIGINT NOT NULL PRIMARY KEY,
            execution_number BIGINT NOT NULL,
            job_status_code TINYINT NOT NULL,
            -- A plain landing's namespace, which its event takes in place of a jobs read.
            namespace_id INT NULL,
            lane_id BIGINT NULL,
            parent_job_id BIGINT NULL,
            parent_released BIT NOT NULL DEFAULT 0,
            lane_promoted BIT NOT NULL DEFAULT 0,
            prior_failure_count INT NOT NULL
        );

        /* A plain batch (the binder marks one with no shape, lane, or parent) takes a short path. */
        /* SQL Server skips @rows completely and updates jobs_state directly from @p_batch. */
        /* Every completion takes the same steps, each skipped when no row needs it. */
        /* Locks: a fire's schedule lock, lanes, checkpoint locks and rows, own and parent jobs_state rows, then
           schedules_state and schedules, in key order. Every join from the batch into jobs or jobs_state seeks
           (docs/sql-internals.md, "Locking reads seek"). */
        IF @p_plain = 1
            BEGIN
                UPDATE r
                SET
                    job_status_code = CASE WHEN c.succeeded = 1 THEN 100 /* JobStatus.Succeeded */ ELSE 200 /* JobStatus.Failed */ END,
                    next_run_at_utc = NULL,
                    failure_count = COALESCE(c.failure_count, r.failure_count),
                    leased_by_worker_id = NULL,
                    lease_expires_at_utc = NULL,
                    retention_until_utc = CASE
                        WHEN c.retention_seconds IS NOT NULL THEN DATEADD(SECOND, c.retention_seconds, @now)
                        ELSE r.retention_until_utc
                    END,
                    result_format_id = c.result_format_id,
                    result = c.result,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id, INSERTED.execution_number, INSERTED.job_status_code, INSERTED.namespace_id, DELETED.failure_count
                INTO @done (job_id, execution_number, job_status_code, namespace_id, prior_failure_count)
                FROM @p_batch c
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = c.job_id
                WHERE
                    r.execution_number = c.execution_number
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    AND r.leased_by_worker_id = @p_leased_by_worker_id
                OPTION (FORCE ORDER, LOOP JOIN);
                SET @landed = @@ROWCOUNT;

                /* A plain landing's event takes the job's definition, tenant and recording from the claim, so it reads no jobs
                   row; a plain job is a root, its own lineage root. */
                /* The event is gated as the full path's below. A batch of first attempts that succeeded under the failures
                   recording, none after counted failures, has none due and skips it. */
                IF EXISTS (
                    SELECT 1
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    WHERE
                        c.event_recording_code = 20 /* EventRecording.Audit */
                        OR c.event_code = 13 /* EventCode.JobFailed */
                        OR d.execution_number > 1
                        OR d.prior_failure_count > 0
                )
                    BEGIN
                        -- SQL Server takes the namespace's event append lock for this insert alone: its sessions would queue on
                        -- the last page of each events index, a row at a time (docs/sql-internals.md, "Event append lock").
                        DECLARE @append_lock NVARCHAR(255) =
                            N'{{schema}}.events.' + CAST((SELECT TOP (1) d.namespace_id FROM @done d) AS NVARCHAR(12));
                        DECLARE @append_lock_result INT;
                        EXEC @append_lock_result = sp_getapplock @append_lock, 'Exclusive', 'Transaction', -1;
                        IF @append_lock_result < 0
                            THROW 51205, 'ACTA:EVENT_APPEND_LOCK:The namespace event append lock was not granted (deadlock victim or cancelled).', 1;

                        INSERT INTO {{schema}}.events (
                            event_code, created_at_utc, namespace_id,
                            entity_code, entity_id,
                            definition_id, tenant_id, lineage_root_job_id,
                            worker_id, execution_number, duration_ms, wait_ms,
                            event_message, details_format_id, details
                        )
                        SELECT
                            c.event_code, @now, d.namespace_id,
                            4 /* EntityKind.Job */, d.job_id,
                            c.definition_id, c.tenant_id, d.job_id,
                            @p_leased_by_worker_id, d.execution_number, c.duration_ms, c.wait_ms,
                            c.event_message,
                            CASE WHEN c.reason IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                            CAST('{"reason":"' + c.reason + '"' + ISNULL(c.reason_facts, '') + '}' AS VARBINARY(MAX))
                        FROM @done d
                        INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                        WHERE
                            c.event_recording_code = 20 /* EventRecording.Audit */
                            OR (
                                c.event_recording_code = 10 /* EventRecording.Failures */
                                AND (
                                    c.event_code = 13 /* EventCode.JobFailed */
                                    OR (c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.prior_failure_count > 0)
                                )
                            )
                            OR (c.alerts_enabled = 1 AND c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.execution_number > 1);

                        EXEC sp_releaseapplock @append_lock, 'Transaction';
                    END
            END
        ELSE
            BEGIN
                INSERT INTO @rows (job_id, execution_number, lane_id, parent_job_id, job_ref, schedule_id)
                SELECT c.job_id, c.execution_number, r.lane_id, j.parent_job_id, j.job_ref, j.schedule_id
                FROM @p_batch c
                INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = c.job_id;

                SELECT
                    @lanes = MAX(CASE WHEN lane_id IS NOT NULL THEN 1 ELSE 0 END),
                    @children = MAX(CASE WHEN parent_job_id IS NOT NULL THEN 1 ELSE 0 END)
                FROM @rows;

                SELECT
                    @waits = MAX(CASE WHEN wait_signal_name IS NOT NULL THEN 1 ELSE 0 END),
                    @shapes = MAX(
                        CASE
                            WHEN reschedule_event_code IS NOT NULL OR handler_job_status_code IS NOT NULL OR final_job_status_code IS NOT NULL THEN 1
                            ELSE 0
                        END
                    ),
                    @recurring = MAX(CASE WHEN final_job_status_code IS NOT NULL THEN 1 ELSE 0 END)
                FROM @p_batch;
                IF EXISTS (SELECT 1 FROM @rows WHERE schedule_id IS NOT NULL)
                    SET @recurring = 1;

                -- Each fired slot's or charged root's namespace schedule lock, shared, before any other lock
                -- (docs/sql-internals.md, "Schedule lock").
                IF @recurring = 1
                    BEGIN
                        DECLARE @schedule_ns INT = (
                            SELECT MIN(r.namespace_id)
                            FROM @p_batch c
                            INNER JOIN @rows x ON x.job_id = c.job_id AND x.execution_number = c.execution_number
                            INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                            WHERE c.final_job_status_code IS NOT NULL OR x.schedule_id IS NOT NULL
                        );
                        DECLARE @schedule_lock NVARCHAR(255), @schedule_lock_result INT;
                        WHILE @schedule_ns IS NOT NULL
                            BEGIN
                                SET @schedule_lock = N'{{schema}}.schedules.' + CAST(@schedule_ns AS NVARCHAR(12));
                                EXEC @schedule_lock_result = sp_getapplock @schedule_lock, 'Shared', 'Transaction', -1;
                                IF @schedule_lock_result < 0
                                    THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
                                SET @schedule_ns = (
                                    SELECT MIN(r.namespace_id)
                                    FROM @p_batch c
                                    INNER JOIN @rows x ON x.job_id = c.job_id AND x.execution_number = c.execution_number
                                    INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                                    WHERE (c.final_job_status_code IS NOT NULL OR x.schedule_id IS NOT NULL) AND r.namespace_id > @schedule_ns
                                );
                            END;
                    END

                IF @lanes = 1
                    BEGIN
                        CREATE TABLE #lanes (lane_id BIGINT NOT NULL PRIMARY KEY);
                        INSERT INTO #lanes (lane_id)
                        SELECT DISTINCT lane_id FROM @rows WHERE lane_id IS NOT NULL;

                        SELECT @locked = COUNT(*)
                        FROM #lanes x
                        INNER JOIN {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON l.lane_id = x.lane_id
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END

                /* Each checkpoint this batch may read or write takes its own lock, as wait_job_signal and raise_job_signal name
                   it, in name order and before any checkpoint or jobs_state row (docs/sql-internals.md, "Step, checkpoint and
                   rate locks"). */
                /* That is each awaited checkpoint under both wait kinds, and each parent's latch for a child here, terminal or
                   not. */
                IF @waits = 1 OR @children = 1
                    BEGIN
                        DECLARE @checkpoint_locks TABLE (name NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);
                        INSERT INTO @checkpoint_locks (name)
                        SELECT CONCAT(N'{{schema}}.checkpoint:', c.job_id, N':', k.kind_code, N':', c.wait_signal_name)
                        FROM @p_batch c
                        CROSS JOIN (VALUES (20 /* CheckpointKind.Signal */), (50 /* CheckpointKind.Child */)) k (kind_code)
                        WHERE c.wait_signal_name IS NOT NULL
                        UNION
                        SELECT CONCAT(N'{{schema}}.checkpoint:', x.parent_job_id, N':50:', x.latch_name)
                        FROM @rows x
                        WHERE x.parent_job_id IS NOT NULL;
                        DECLARE @checkpoint_lock NVARCHAR(255) = (SELECT MIN(name) FROM @checkpoint_locks), @checkpoint_lock_result INT;
                        WHILE @checkpoint_lock IS NOT NULL
                            BEGIN
                                -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
                                EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
                                IF @checkpoint_lock_result < 0
                                    THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;
                                SET @checkpoint_lock = (SELECT MIN(name) FROM @checkpoint_locks WHERE name > @checkpoint_lock);
                            END;
                    END

                /* The awaited checkpoint is the only place a wait's deadline lives, and a raise that won the race lands the job
                   Ready. */
                /* SQL Server holds its lock, which is what settles that race. Cast the NVARCHAR TVP value to UTF-8 VARCHAR on
                   the TVP side so s.checkpoint_name seeks with zero CONVERT_IMPLICIT while SqlDataRecord keeps non-ASCII UTF-8
                   signal names lossless on the TDS wire. */
                IF @waits = 1
                    UPDATE x
                    SET sig_state = COALESCE(s.checkpoint_status_code, 110 /* CheckpointStatus.Set */), sig_due = s.due_at_utc
                    FROM @rows x
                    INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number AND c.wait_signal_name IS NOT NULL
                    LEFT JOIN {{schema}}.checkpoints s WITH (UPDLOCK, FORCESEEK)
                        ON
                            s.job_id = x.job_id
                            AND s.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                            AND s.checkpoint_name = c.wait_signal_name
                    OPTION (FORCE ORDER, LOOP JOIN);

                -- A batch with a child that can land takes its rows and those parents in one job id order: in two ordered
                -- passes, two batches that each hold a row the other needs as a parent deadlock. A row that waits or re-arms
                -- cannot land terminal, so its parent stays out of the locks.
                IF @children = 1
                    BEGIN
                        DECLARE @state_locks TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
                        INSERT INTO @state_locks (job_id)
                        SELECT x.job_id
                        FROM @rows x
                        UNION
                        SELECT x.parent_job_id
                        FROM @rows x
                        INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number
                        WHERE x.parent_job_id IS NOT NULL AND c.wait_signal_name IS NULL AND c.reschedule_event_code IS NULL;

                        SELECT @locked = COUNT(*)
                        FROM @state_locks x
                        INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = x.job_id
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END

                /* Each completion's jobs_state row is locked by its key, in job id order. */
                /* A row that re-arms, waits, is held, or fires stays Executing and leased here and takes its status, and a fire
                   its result (ck_jobs_state_result_idle), with its next run below: it enters ix_jobs_state_claim_ready once, and
                   a consumed timer never meets ck_jobs_state_ready_due. A terminal landing clears its next run here. */
                UPDATE r
                SET
                    job_status_code = CASE WHEN s.shaped = 1 THEN r.job_status_code ELSE s.to_status END,
                    next_run_at_utc = CASE
                        WHEN s.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) THEN NULL
                        ELSE r.next_run_at_utc
                    END,
                    failure_count = COALESCE(c.failure_count, r.failure_count),
                    leased_by_worker_id = CASE WHEN s.shaped = 1 THEN r.leased_by_worker_id END,
                    lease_expires_at_utc = CASE WHEN s.shaped = 1 THEN r.lease_expires_at_utc END,
                    retention_until_utc = CASE
                        WHEN
                            s.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                            AND c.retention_seconds IS NOT NULL
                            THEN DATEADD(SECOND, c.retention_seconds, @now)
                        ELSE r.retention_until_utc
                    END,
                    result_format_id = CASE WHEN s.shaped = 1 THEN r.result_format_id ELSE c.result_format_id END,
                    result = CASE WHEN s.shaped = 1 THEN r.result ELSE c.result END,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id, INSERTED.execution_number, s.to_status, x.lane_id, x.parent_job_id, DELETED.failure_count
                INTO @done (job_id, execution_number, job_status_code, lane_id, parent_job_id, prior_failure_count)
                FROM @rows x
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = x.job_id
                INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number
                CROSS APPLY (
                    SELECT CASE
                        WHEN c.wait_signal_name IS NOT NULL AND x.sig_state = 110 /* CheckpointStatus.Set */ THEN 10 /* JobStatus.Ready */
                        WHEN c.wait_signal_name IS NOT NULL THEN 20 /* JobStatus.Suspended */
                        WHEN c.reschedule_event_code IS NOT NULL THEN 10 /* JobStatus.Ready */
                        WHEN c.handler_job_status_code IS NOT NULL THEN c.handler_job_status_code
                        WHEN c.final_job_status_code IS NOT NULL THEN c.final_job_status_code
                        WHEN c.succeeded = 1 THEN 100 /* JobStatus.Succeeded */
                        ELSE 200 /* JobStatus.Failed */
                    END AS to_status,
                    CASE
                        WHEN c.reschedule_event_code IS NOT NULL OR c.handler_job_status_code IS NOT NULL OR c.final_job_status_code IS NOT NULL THEN 1
                        ELSE 0
                    END AS shaped
                ) s
                WHERE
                    r.execution_number = x.execution_number
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    AND r.leased_by_worker_id = @p_leased_by_worker_id
                OPTION (FORCE ORDER);
            END;

        -- A recurring fire takes both in its own step, from the schedules as they stand after the advance.
        IF @shapes = 1
            UPDATE r
            SET
                job_status_code = d.job_status_code,
                leased_by_worker_id = NULL,
                lease_expires_at_utc = NULL,
                next_run_at_utc = CASE
                    WHEN c.wait_signal_name IS NOT NULL AND x.sig_state = 110 /* CheckpointStatus.Set */ THEN @now
                    WHEN c.wait_signal_name IS NOT NULL THEN x.sig_due
                    WHEN c.reschedule_event_code IS NOT NULL
                        THEN COALESCE(c.reschedule_resume_at_utc, DATEADD(SECOND, c.reschedule_delay_seconds, @now))
                    -- A handler's pause keeps a next run, which marks it held with its firing outstanding.
                    WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN @now
                    ELSE NULL
                END
            FROM @done d
            INNER JOIN @rows x ON x.job_id = d.job_id AND x.execution_number = d.execution_number
            INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
            INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = d.job_id
            WHERE (c.reschedule_event_code IS NOT NULL OR c.handler_job_status_code IS NOT NULL) AND c.final_job_status_code IS NULL;

        IF @p_plain = 0
            BEGIN
            IF @recurring = 1
                BEGIN
                    -- A slot's final landing: the status the finalizer said, the lease goes, the next run is what it said (none for
                    -- Idle), and a success keeps its result.
                    UPDATE r
                    SET
                        job_status_code = d.job_status_code,
                        next_run_at_utc = c.job_next_run_at_utc,
                        leased_by_worker_id = NULL,
                        lease_expires_at_utc = NULL,
                        result_format_id = c.result_format_id,
                        result = c.result
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = d.job_id
                    WHERE c.final_job_status_code IS NOT NULL;
                END

            /* The attempt's own event under the recording gate (EventRecording) plus the alert overlay, which writes a
               one-shot's success past attempt 1, since a restart zeroes the count yet the success must resolve what the
               failure opened; a recurring fire keeps the recovery rule, or every idle tick would write. */
            /* Details are fixed words and names, so the JSON needs no escaping. */
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                worker_id, execution_number, duration_ms, wait_ms,
                event_message, details_format_id, details
            )
            SELECT
                c.event_code, @now, j.namespace_id,
                4 /* EntityKind.Job */, d.job_id,
                j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                @p_leased_by_worker_id, d.execution_number, c.duration_ms, c.wait_ms,
                -- A yield carries no sentence: the job's event below says what the job did.
                CASE WHEN c.event_code <> 12 /* EventCode.JobExecutionYielded */ THEN c.event_message END,
                CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                CAST(x.details AS VARBINARY(MAX))
            FROM @done d
            INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
            CROSS APPLY (
                SELECT CASE
                    WHEN c.event_code = 9 /* EventCode.JobExecutionFailed */
                        THEN ',"to":"' + CASE d.job_status_code
                            WHEN 10 /* JobStatus.Ready */ THEN 'ready'
                            WHEN 20 /* JobStatus.Suspended */ THEN 'suspended'
                            WHEN 30 /* JobStatus.Paused */ THEN 'paused'
                            WHEN 40 /* JobStatus.Idle */ THEN 'idle'
                        END + '"'
                    WHEN c.event_code = 12 /* EventCode.JobExecutionYielded */
                        THEN ',"outcome":"' + CASE
                            WHEN c.reschedule_event_code = 25 /* EventCode.JobSuspended */ THEN 'suspended'
                            WHEN c.reschedule_event_code = 23 /* EventCode.JobSlept */ THEN 'slept'
                            WHEN c.reschedule_event_code IS NOT NULL THEN 'rescheduled'
                            WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 'paused'
                            ELSE 'cancelled'
                        END + '"'
                END AS head
            ) h
            CROSS APPLY (
                SELECT NULLIF(CONCAT('{', STUFF(CONCAT(h.head, ',"reason":"' + c.reason + '"', c.reason_facts), 1, 1, ''), '}'), '{}') AS details
            ) x
            WHERE
                j.event_recording_code = 20 /* EventRecording.Audit */
                OR (
                    j.event_recording_code = 10 /* EventRecording.Failures */
                    AND (
                        c.event_code IN (9 /* EventCode.JobExecutionFailed */, 13 /* EventCode.JobFailed */)
                        OR (c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.prior_failure_count > 0)
                    )
                )
                OR (
                    c.alerts_enabled = 1
                    AND c.event_code = 11 /* EventCode.JobExecutionSucceeded */
                    AND d.execution_number > 1
                    AND c.final_job_status_code IS NULL
                );

            -- At Audit each shape also says what it did: held or cancelled a slot, re-armed, or held by its handler.
            IF @shapes = 1
                INSERT INTO {{schema}}.events (
                    event_code, created_at_utc, namespace_id,
                    entity_code, entity_id,
                    definition_id, tenant_id, lineage_root_job_id,
                    worker_id, execution_number,
                    event_message, details_format_id, details
                )
                SELECT
                    k.event_code, @now, j.namespace_id,
                    4 /* EntityKind.Job */, d.job_id,
                    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                    @p_leased_by_worker_id, d.execution_number,
                    c.event_message,
                    CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                    CAST(x.details AS VARBINARY(MAX))
                FROM @done d
                INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                CROSS APPLY (
                    VALUES
                    (
                        1,
                        -- A slot held by its handler, or cancelled by it; a settled firing needs no shape event beside the attempt's.
                        CASE c.final_job_status_code
                            WHEN 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
                            WHEN 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
                        END
                    ),
                    (
                        2,
                        -- A wait whose signal had already arrived landed Ready and re-armed nothing.
                        CASE
                            WHEN c.reschedule_event_code IS NOT NULL AND NOT (c.wait_signal_name IS NOT NULL AND d.job_status_code = 10 /* JobStatus.Ready */)
                                THEN c.reschedule_event_code
                        END
                    ),
                    (
                        3,
                        CASE
                            WHEN c.handler_job_status_code = 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
                            WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
                        END
                    )
                ) k (ord, event_code)
                CROSS APPLY (SELECT '{"reason":"' + c.reason + '"' + ISNULL(c.reason_facts, '') + '}' AS details) x
                WHERE j.event_recording_code = 20 /* EventRecording.Audit */ AND k.event_code IS NOT NULL
                ORDER BY d.job_id, k.ord;

            -- A child that landed terminal sets its latch on the parent and wakes a Suspended parent that waits on it: only
            -- a latch that was Pending releases, so another child landing costs the parent no execution.
            IF @children = 1
                BEGIN
                    CREATE TABLE #parents (
                        parent_job_id BIGINT NOT NULL,
                        child_job_id BIGINT NOT NULL,
                        child_ref UNIQUEIDENTIFIER NOT NULL,
                        child_status TINYINT NOT NULL,
                        latch_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                        envelope VARBINARY(MAX) NOT NULL,
                        reason VARCHAR(64) NULL,
                        event_message NVARCHAR(512) NULL,
                        latch_state TINYINT NULL,
                        parent_status TINYINT NULL,
                        parent_execution BIGINT NULL,
                        -- The latches' own key order.
                        PRIMARY KEY (parent_job_id, latch_name)
                    );

                    INSERT INTO #parents (parent_job_id, child_job_id, child_ref, child_status, latch_name, envelope, reason, event_message)
                    SELECT
                        d.parent_job_id,
                        d.job_id,
                        x.job_ref,
                        d.job_status_code,
                        x.latch_name,
                        -- The collation goes on the text before the cast, so a failure message reaches the bytes as UTF-8.
                        CAST(
                            CAST(
                                (
                                    N'{"status":' + CAST(d.job_status_code AS NVARCHAR(3))
                                    + N',"executionNumber":' + CAST(d.execution_number AS NVARCHAR(20))
                                    -- A failed landing carries its message, so the parent's outcome can say why without reading the child's
                                    -- timeline.
                                    + CASE
                                        WHEN d.job_status_code = 200 /* JobStatus.Failed */ AND c.event_message IS NOT NULL
                                            THEN N',"failureMessage":"' + STRING_ESCAPE(c.event_message, 'json') + N'"'
                                        ELSE N''
                                    END
                                    + N'}'
                                ) COLLATE Latin1_General_100_BIN2_UTF8
                                AS VARCHAR(MAX)
                            ) AS VARBINARY(MAX)
                        ),
                        c.reason,
                        /* The landing names the child as its parent named it, how it ended, and the child's own message. */
                        /* The cast caps it in UTF-16 units, which LEFT does not count under a supplementary-character collation. */
                        CAST(LEFT(
                            N'Child '
                            + COALESCE(
                                N'''' + j.idempotency_key COLLATE DATABASE_DEFAULT + N'''',
                                N'job_' + LOWER(REPLACE(CONVERT(CHAR(36), x.job_ref), '-', ''))
                            )
                            + N' '
                            + CASE d.job_status_code
                                WHEN 100 /* JobStatus.Succeeded */ THEN N'succeeded'
                                WHEN 200 /* JobStatus.Failed */ THEN N'failed'
                                ELSE N'cancelled'
                            END + COALESCE(N': ' + c.event_message, N'.'),
                            512
                        ) AS NVARCHAR(512))
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN @rows x ON x.job_id = d.job_id AND x.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    WHERE
                        d.parent_job_id IS NOT NULL
                        AND d.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

                    UPDATE p
                    SET latch_state = s.checkpoint_status_code
                    FROM #parents p
                    LEFT JOIN {{schema}}.checkpoints s WITH (UPDLOCK, FORCESEEK)
                        ON s.job_id = p.parent_job_id AND s.checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND s.checkpoint_name = p.latch_name
                    OPTION (FORCE ORDER, LOOP JOIN);

                    UPDATE p
                    SET parent_status = pr.job_status_code, parent_execution = pr.execution_number
                    FROM #parents p
                    INNER JOIN {{schema}}.jobs_state pr WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON pr.job_id = p.parent_job_id
                    OPTION (FORCE ORDER, LOOP JOIN);

                    /* No revival: an Expired latch already resolved the parent's wait TimedOut, so a child landing afterwards writes
                       no latch and releases no parent. The audit event still records that it happened. A parent already finished
                       takes the latch too, for a restart to read, and is not woken. */
                    /* The wait resolved under this same checkpoint lock. A parent that is gone has no status. */
                    UPDATE s
                    SET
                        checkpoint_status_code = 110 /* CheckpointStatus.Set */,
                        value_format_id = 1 /* JobPayloadFormat.Json */,
                        value = p.envelope,
                        execution_number = NULL,
                        modified_at_utc = @now,
                        version = s.version + 1
                    FROM #parents p
                    INNER JOIN {{schema}}.checkpoints s WITH (FORCESEEK)
                        ON s.job_id = p.parent_job_id AND s.checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND s.checkpoint_name = p.latch_name
                    WHERE p.latch_state <> 150 /* CheckpointStatus.Expired */;

                    INSERT INTO {{schema}}.checkpoints (
                        job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
                        execution_number, created_at_utc, modified_at_utc, version
                    )
                    SELECT
                        p.parent_job_id, 50 /* CheckpointKind.Child */, p.latch_name,
                        110 /* CheckpointStatus.Set */, 1 /* JobPayloadFormat.Json */, p.envelope,
                        NULL, @now, @now, 0
                    FROM #parents p
                    WHERE p.latch_state IS NULL AND p.parent_status IS NOT NULL
                    OPTION (LOOP JOIN);

                    UPDATE pr
                    SET
                        job_status_code = 10 /* JobStatus.Ready */,
                        next_run_at_utc = @now,
                        modified_at_utc = @now,
                        version = pr.version + 1
                    FROM (
                        SELECT DISTINCT parent_job_id
                        FROM #parents
                        WHERE
                            parent_status = 20 /* JobStatus.Suspended */
                            AND latch_state = 10 /* CheckpointStatus.Pending */
                    ) w
                    INNER JOIN {{schema}}.jobs_state pr WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON pr.job_id = w.parent_job_id
                    WHERE pr.job_status_code = 20 /* JobStatus.Suspended */;

                    /* The raised event goes once per child, then the resumed event once per parent. */
                    /* The child's reason and message ride the parent's event, the message capped because it can already sit at the
                       column width. */
                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        event_message, details_format_id, details
                    )
                    SELECT
                        22 /* EventCode.JobSignalRaised */, @now, pj.namespace_id,
                        4 /* EntityKind.Job */, p.parent_job_id,
                        pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id),
                        p.parent_execution,
                        CASE
                            WHEN p.latch_state = 150 /* CheckpointStatus.Expired */
                                THEN CAST(LEFT(
                                    COALESCE(p.event_message + N' ', N'') + N'Child outcome not applied: the wait had already expired.',
                                    512
                                ) AS NVARCHAR(512))
                            ELSE p.event_message
                        END,
                        -- The details name the child by its ref and how it ended, beside the reason it ended with.
                        1 /* JobPayloadFormat.Json */,
                        CAST(
                            '{' + COALESCE('"reason":"' + p.reason + '",', '')
                            + '"child":"job_' + LOWER(REPLACE(CONVERT(CHAR(36), p.child_ref), '-', ''))
                            + '","status":"'
                            + CASE p.child_status
                                WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                                WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                                ELSE 'cancelled'
                            END
                            + '"}'
                            AS VARBINARY(MAX)
                        )
                    FROM #parents p
                    INNER JOIN {{schema}}.jobs pj WITH (FORCESEEK) ON pj.job_id = p.parent_job_id
                    WHERE pj.event_recording_code = 20 /* EventRecording.Audit */ AND p.parent_status IS NOT NULL
                    ORDER BY p.parent_job_id, p.child_job_id;

                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        details_format_id, details
                    )
                    SELECT
                        20 /* EventCode.JobResumed */, @now, pj.namespace_id,
                        4 /* EntityKind.Job */, w.parent_job_id,
                        pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id),
                        w.parent_execution,
                        1 /* JobPayloadFormat.Json */, CAST('{"reason":"signal-released"}' AS VARBINARY(MAX))
                    FROM (
                        SELECT DISTINCT parent_job_id, parent_execution
                        FROM #parents
                        WHERE
                            parent_status = 20 /* JobStatus.Suspended */
                            AND latch_state = 10 /* CheckpointStatus.Pending */
                    ) w
                    INNER JOIN {{schema}}.jobs pj WITH (FORCESEEK) ON pj.job_id = w.parent_job_id
                    WHERE pj.event_recording_code = 20 /* EventRecording.Audit */;

                    UPDATE d
                    SET parent_released = 1
                    FROM @done d
                    INNER JOIN #parents p ON p.child_job_id = d.job_id
                    WHERE
                        p.parent_status = 20 /* JobStatus.Suspended */
                        AND p.latch_state = 10 /* CheckpointStatus.Pending */;
                END

            IF @recurring = 1
                BEGIN
                    DECLARE @settled TABLE (job_id BIGINT NOT NULL PRIMARY KEY, schedule_id INT NULL);
                    DECLARE @wake_schedules TABLE (schedule_id INT NOT NULL PRIMARY KEY);
                    DECLARE @policy_schedules TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY,
                        job_id BIGINT NOT NULL
                    );
                    DECLARE @schedule_locks TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY
                    );
                    DECLARE @policy_paused TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY,
                        schedule_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                        job_id BIGINT NOT NULL
                    );

                    -- The envelope settles once: a slot's when the slot lands Idle, Failed, or Cancelled, a charged root's when the
                    -- root lands terminal.
                    UPDATE cp
                    SET
                        checkpoint_status_code = CASE
                            WHEN d.job_status_code = 220 /* JobStatus.Cancelled */ THEN 220 /* CheckpointStatus.Cancelled */
                            WHEN d.job_status_code = 200 /* JobStatus.Failed */ OR c.succeeded = 0 THEN 200 /* CheckpointStatus.Failed */
                            ELSE 100 /* CheckpointStatus.Succeeded */
                        END,
                        execution_number = c.execution_number,
                        modified_at_utc = @now,
                        version = cp.version + 1
                    OUTPUT INSERTED.job_id, j.schedule_id INTO @settled (job_id, schedule_id)
                    FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
                    INNER JOIN @done d ON d.job_id = cp.job_id
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    WHERE
                        cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                        AND cp.checkpoint_name = 'sys.firing'
                        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                        AND (
                            (j.job_kind_code = 20 /* JobKind.Permanent */ AND d.job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                            OR (j.schedule_id IS NOT NULL AND d.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                        );

                    INSERT INTO @wake_schedules (schedule_id)
                    SELECT DISTINCT js.schedule_id
                    FROM @done d
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = d.job_id AND js.job_id IS NOT NULL
                    WHERE
                        d.job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                        AND j.job_kind_code = 20 /* JobKind.Permanent */;

                    /* The firing failure policy pauses only the failing firing's schedule on PerOccurrence (isolating other tenants)
                       and the slot's active schedules on Permanent. */
                    /* PerOccurrence joins on js.schedule_id = j.schedule_id, Permanent on js.job_id = j.job_id. Handler-failed slots
                       are not failed firings. */
                    INSERT INTO @policy_schedules (schedule_id, job_id)
                    SELECT js.schedule_id, j.job_id
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = j.job_id AND js.job_id IS NOT NULL
                    WHERE
                        j.job_kind_code = 20 /* JobKind.Permanent */
                        AND d.job_status_code = 40 /* JobStatus.Idle */
                        AND c.succeeded = 0
                        AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                        AND jd.definition_status_code = 10 /* DefinitionStatus.Active */;

                    INSERT INTO @policy_schedules (schedule_id, job_id)
                    SELECT js.schedule_id, f.job_id
                    FROM (
                        SELECT
                            j.job_id, j.schedule_id,
                            ROW_NUMBER() OVER (PARTITION BY j.schedule_id ORDER BY j.created_at_utc, j.job_id) AS rn
                        FROM @done d
                        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
                        WHERE
                            j.schedule_id IS NOT NULL
                            AND d.job_status_code = 200 /* JobStatus.Failed */
                            AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                            AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
                    ) f
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = f.schedule_id
                    WHERE f.rn = 1;

                    /* Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
                       lock"). */
                    /* SQL Server locks them one id at a time. */
                    INSERT INTO @schedule_locks (schedule_id)
                    SELECT w.schedule_id FROM @wake_schedules w
                    UNION
                    SELECT x.schedule_id FROM @settled x WHERE x.schedule_id IS NOT NULL
                    UNION
                    SELECT p.schedule_id FROM @policy_schedules p;

                    IF EXISTS (SELECT 1 FROM @schedule_locks)
                        BEGIN
                            DECLARE @lock_schedule_id INT = (SELECT MIN(k.schedule_id) FROM @schedule_locks k);
                            DECLARE @schedule_state_lock INT;
                            WHILE @lock_schedule_id IS NOT NULL
                                BEGIN
                                    SELECT @schedule_state_lock = st.schedule_id
                                    FROM {{schema}}.schedules_state st WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                                    WHERE st.schedule_id = @lock_schedule_id;
                                    SET @lock_schedule_id = (SELECT MIN(k.schedule_id) FROM @schedule_locks k WHERE k.schedule_id > @lock_schedule_id);
                                END;
                        END

                    IF EXISTS (SELECT 1 FROM @policy_schedules)
                        BEGIN
                            UPDATE js
                            SET
                                schedule_status_code = 30 /* ScheduleStatus.Paused */,
                                paused_until_utc = NULL,
                                pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
                                modified_at_utc = @now,
                                version = js.version + 1
                            OUTPUT INSERTED.schedule_id, INSERTED.schedule_name, p.job_id INTO @policy_paused (schedule_id, schedule_name, job_id)
                            FROM @policy_schedules p
                            INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = p.schedule_id
                            WHERE js.schedule_status_code = 10 /* ScheduleStatus.Active */
                            OPTION (FORCE ORDER, LOOP JOIN);

                        END

                    /* A permanent slot that landed Idle, Failed, or Cancelled settled its firing, so every member schedule parked on
                       the slot evaluates again; completion never moves a cursor. A charged root releases its schedule's capacity for
                       the envelope it settled above, and wakes the schedule when it waited for that capacity. */
                    /* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
                       wake). */
                    UPDATE st
                    SET
                        outstanding_count = st.outstanding_count - k.released,
                        next_evaluation_at_utc = CASE
                            WHEN k.paused = 1 THEN NULL
                            WHEN
                                (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                                OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                                THEN @now
                            ELSE st.next_evaluation_at_utc
                        END,
                        evaluation_status_code = CASE
                            WHEN
                                (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                                OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                                THEN 10 /* ScheduleEvaluationStatus.Scheduled */
                            ELSE st.evaluation_status_code
                        END,
                        modified_at_utc = @now,
                        version = st.version + 1
                    FROM (
                        SELECT u.schedule_id, SUM(u.released) AS released, MAX(u.paused) AS paused, MAX(u.slot_wake) AS slot_wake
                        FROM (
                            SELECT w.schedule_id, 0 AS released, 0 AS paused, 1 AS slot_wake
                            FROM @wake_schedules w
                            UNION ALL
                            SELECT x.schedule_id, 1, 0, 0
                            FROM @settled x
                            WHERE x.schedule_id IS NOT NULL
                            UNION ALL
                            SELECT p.schedule_id, 0, 1, 0
                            FROM @policy_paused p
                        ) u
                        GROUP BY u.schedule_id
                    ) k
                    INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = k.schedule_id
                    WHERE
                        k.released > 0
                        OR k.paused = 1
                        OR (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                    OPTION (FORCE ORDER, LOOP JOIN);

                    IF EXISTS (SELECT 1 FROM @policy_paused)
                        INSERT INTO {{schema}}.events (
                            event_code, created_at_utc, namespace_id, entity_code, entity_id,
                            definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
                        SELECT
                            37 /* EventCode.SchedulePaused */, @now, j.namespace_id, 4 /* EntityKind.Job */, p.job_id,
                            j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id), r.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
                            1 /* JobPayloadFormat.Json */, CONVERT(VARBINARY(MAX), '{"schedule":"' + p.schedule_name + '","reason":"firing-failed"}')
                        FROM @policy_paused p
                        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = p.job_id
                        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = p.job_id;
                END

            /* A laned job that finished, or that its handler paused, leaves the lane with no runner: the first unfinished
               member by position becomes Ready at its own due instant or now when it is Blocked, and any other head keeps
               the lane. */
            /* The lane lock taken above makes the read and the write one step. */
            IF @lanes = 1
                BEGIN
                    CREATE TABLE #promoted (lane_id BIGINT NOT NULL PRIMARY KEY);

                    UPDATE m
                    SET
                        job_status_code = 10 /* JobStatus.Ready */,
                        next_run_at_utc = CASE WHEN m.next_run_at_utc > @now THEN m.next_run_at_utc ELSE @now END,
                        modified_at_utc = @now,
                        version = m.version + 1
                    OUTPUT INSERTED.lane_id INTO #promoted (lane_id)
                    FROM (
                        SELECT DISTINCT d.lane_id
                        FROM @done d
                        WHERE
                            d.lane_id IS NOT NULL
                            AND d.job_status_code IN (
                                30 /* JobStatus.Paused */, 100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */,
                                220 /* JobStatus.Cancelled */
                            )
                    ) settled
                    CROSS APPLY (
                        SELECT TOP (1) h.job_id, h.job_status_code
                        FROM {{schema}}.jobs_state h WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                        WHERE
                            h.lane_id = settled.lane_id
                            AND h.lane_id IS NOT NULL
                            AND h.job_status_code IN (
                                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                            )
                        ORDER BY h.lane_position
                    ) head
                    INNER JOIN {{schema}}.jobs_state m WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON m.job_id = head.job_id
                    WHERE head.job_status_code = 15 /* JobStatus.Blocked */ AND m.job_status_code = 15 /* JobStatus.Blocked */;

                    UPDATE d
                    SET lane_promoted = 1
                    FROM @done d
                    INNER JOIN #promoted p ON p.lane_id = d.lane_id;
                END
            END

        /* A plain batch answers only the completions it did not land, which CompleteExecutionsHandler completes with the
           landed ones. */
        /* The answer is a statement of its own, so it reads a row the landing waited for as the other transaction
           committed it. */
        /* No result set when every one landed. */
        IF @p_plain = 0 OR @landed < (SELECT COUNT(*) FROM @p_batch)
            SELECT
                c.job_id,
                c.execution_number,
                CASE
                    WHEN d.job_id IS NOT NULL THEN 1 /* CompleteExecutionsAction.Completed */
                    WHEN
                        r.job_status_code IS NULL
                        OR r.job_status_code IN (
                            100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                        )
                        THEN 3 /* CompleteExecutionsAction.AlreadyTerminal */
                    WHEN r.leased_by_worker_id IS NULL OR r.leased_by_worker_id <> @p_leased_by_worker_id
                        THEN 2 /* CompleteExecutionsAction.NotOwner */
                    ELSE 3 /* CompleteExecutionsAction.AlreadyTerminal */
                END AS action,
                r.job_status_code AS final_job_status_code,
                r.next_run_at_utc AS final_next_run_at_utc,
                @now AS db_now,
                CAST(COALESCE(d.parent_released, 0) AS TINYINT) AS parent_released,
                CAST(COALESCE(d.lane_promoted, 0) AS TINYINT) AS lane_promoted
            FROM @p_batch c
            LEFT JOIN @done d ON d.job_id = c.job_id AND d.execution_number = c.execution_number
            LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
            WHERE @p_plain = 0 OR d.job_id IS NULL;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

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
GO

-- Lock order: the batch's lanes in id order, the parent's jobs_state row (when fenced), then the parent jobs
-- rows in id order (docs/sql-internals.md, "Lane lock order", "Job lock order" and "Execution fence").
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

        -- SQL Server owns a local transaction only when invoked outside one. Inside a caller's transaction (direct
        -- transactional enqueue) the entry count is > 0: run the work but neither commit nor roll back it; on error
        -- rethrow and let the caller roll back the whole transaction.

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

        /* A plain batch skips the lane, parent and tenant work below. */
        /* SQL Server finds one itself: no parents, no tenants, no row or definition lanes, and no parent execution
           fence. */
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

        IF @plain = 1
            BEGIN
                -- The plain path skips @resolved, @lanes, @parents, and tenant lookups.
                IF EXISTS (SELECT 1 FROM @routes WHERE ns_status <> 10 /* NamespaceStatus.Active */)
                    THROW 50005, 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.', 1;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_status <> 10 /* DefinitionStatus.Active */)
                    THROW 50003, 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.', 1;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_tenant_req = 20 /* TenantRequirement.Required */)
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
                                10 /* JobKind.Ordinary */, src.job_ref, NULL, NULL,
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
                        -- Keyed plain batch: an UPDLOCK seek finds the stored keys (no range locks), then O(N) MERGE ... OUTPUT inserts
                        -- the rest, as enqueue_job does for one key.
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
                                10 /* JobKind.Ordinary */, src.job_ref, NULL, NULL,
                                src.idempotency_key, src.correlation_key,
                                src.ns_id, src.def_id, NULL,
                                src.input_format_id, src.input,
                                src.concurrency_key, src.def_event_recording,
                                @now
                            )
                        OUTPUT src.ordinal, INSERTED.job_id, INSERTED.job_ref
                        INTO @inserted (ordinal, job_id, job_ref);
                    END;

                IF @p_has_tags = 1
                    INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
                    SELECT
                        4 /* EntityKind.Job */,
                        i.job_id,
                        t.tag_name,
                        t.tag_value,
                        t.tag_value_search
                    FROM @p_tags t
                    INNER JOIN @inserted i ON i.ordinal = t.ordinal;

                INSERT INTO {{schema}}.jobs_state (
                    job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                    execution_number, failure_count, retention_until_utc,
                    modified_at_utc, version
                )
                SELECT
                    i.job_id,
                    rt.ns_id,
                    10 /* JobStatus.Ready */,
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
                ORDER BY i.job_id
                OPTION (LOOP JOIN);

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
                        WHERE r.ns_status <> 10 /* NamespaceStatus.Active */ AND b.parent_job_id IS NULL
                    )
                    BEGIN
                        THROW 50005, 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.', 1;
                    END;

                IF EXISTS (SELECT 1 FROM @routes WHERE def_status <> 10 /* DefinitionStatus.Active */)
                    BEGIN
                        THROW 50003, 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.', 1;
                    END;

                /* Missing lanes are inserted in namespace and name order, then the whole set is locked in id order
                   (docs/sql-internals.md, "Lane lock order"). An unlaned batch skips all of it. */
                /* SQL Server inserts them without a range lock. */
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

                /* Ready versus Blocked is read after the lane locks, which only a per-statement snapshot sees. */
                /* On SQL Server a SNAPSHOT transaction (level 5) never sees it. */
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

                -- Every keyed writer seeks its keys under UPDLOCK (no range locks), as enqueue_job does for one key.
                IF @has_keys = 1
                    BEGIN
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
                        /* A child batch its parent's handler starts lands only while that attempt holds the parent's row
                           (docs/sql-internals.md, "Job lock order" and "Execution fence"). */
                        /* SQL Server update-locks that row after lanes and before the parent's jobs row. */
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
                                AND fr.job_status_code = 50 /* JobStatus.Executing */
                                AND fr.execution_number = @p_parent_execution_number
                                AND fr.leased_by_worker_id = @p_parent_worker_id
                        )
                            THROW 50012, 'ACTA:EXECUTION_FENCED:enqueue_jobs: the parent job is no longer executing this attempt.', 1;
                    END;

                DECLARE @parents TABLE (
                    ordinal INT PRIMARY KEY,
                    lineage_root_job_id BIGINT NOT NULL,
                    correlation_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                    tenant_id INT NULL
                );

                IF EXISTS (SELECT 1 FROM @p_batch WHERE parent_job_id IS NOT NULL)
                    BEGIN
                        -- An unfenced batch can name several parents: one pass in id order locks each one's jobs row alone, so two
                        -- batches naming the same parents never deadlock and no engine pass waits for the batch. The statement after it
                        -- reads their status (docs/sql-internals.md, "A read after a lock").
                        IF @p_parent_execution_number IS NULL
                            BEGIN
                                DECLARE @parent_locks TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
                                DECLARE @parents_locked INT;
                                INSERT INTO @parent_locks (job_id)
                                SELECT DISTINCT parent_job_id
                                FROM @p_batch
                                WHERE parent_job_id IS NOT NULL;

                                SELECT @parents_locked = COUNT(*)
                                FROM @parent_locks x
                                INNER JOIN {{schema}}.jobs pj WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON pj.job_id = x.job_id
                                OPTION (FORCE ORDER, LOOP JOIN);
                            END;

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
                            AND pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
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

                -- Tenant checks run after the parent execution fence so a superseded attempt is always refused as fenced rather
                -- than masked by a later tenant suspension.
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
                                WHERE t.tenant_status_code <> 10 /* TenantStatus.Active */
                            )
                            BEGIN
                                THROW 50006, 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.', 1;
                            END;
                    END;

                IF
                    EXISTS (
                        SELECT 1
                        FROM @resolved r
                        INNER JOIN @p_batch b ON b.ordinal = r.ordinal
                        LEFT JOIN @parents p ON p.ordinal = b.ordinal
                        WHERE
                            r.def_tenant_req = 20 /* TenantRequirement.Required */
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
                            r.def_tenant_req = 30 /* TenantRequirement.Forbidden */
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
                                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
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

                -- A key another tenant's job holds refuses the whole batch, naming neither: the caller learns only that it is
                -- taken.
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

                IF @laned = 1
                    BEGIN
                        /* Each lane hands the batch one range of positions. */
                        /* One position for every row naming it. */
                        DECLARE @lane_ranges TABLE (lane_id BIGINT PRIMARY KEY, last_position BIGINT NOT NULL);
                        UPDATE l
                        SET last_position = l.last_position + w.row_count
                        OUTPUT INSERTED.lane_id, INSERTED.last_position INTO @lane_ranges (lane_id, last_position)
                        FROM {{schema}}.lanes l WITH (FORCESEEK, ROWLOCK)
                        INNER JOIN (
                            SELECT h.lane_id, COUNT(*) AS row_count
                            FROM @resolved h
                            WHERE h.lane_id IS NOT NULL
                            GROUP BY h.lane_id
                        ) w ON w.lane_id = l.lane_id;

                        -- A lane's rows take the top of the range its counter moved past, in ordinal order.
                        UPDATE r
                        SET lane_position = n.taken_position
                        FROM @resolved r
                        INNER JOIN (
                            SELECT
                                h.ordinal,
                                g.last_position + 1 - ROW_NUMBER() OVER (PARTITION BY h.lane_id ORDER BY h.ordinal DESC) AS taken_position
                            FROM @resolved h
                            INNER JOIN @lane_ranges g ON g.lane_id = h.lane_id
                        ) n ON n.ordinal = r.ordinal;
                    END;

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
                            WHEN r.def_tenant_req = 30 /* TenantRequirement.Forbidden */ THEN NULL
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
                        10 /* JobKind.Ordinary */, src.job_ref, src.lineage_root_job_id, src.parent_job_id,
                        src.idempotency_key, src.correlation_key,
                        src.ns_id, src.def_id, src.tenant_id,
                        src.input_format_id, src.input,
                        src.concurrency_key, src.def_event_recording,
                        @now
                    )
                OUTPUT src.ordinal, INSERTED.job_id, INSERTED.job_ref
                INTO @inserted (ordinal, job_id, job_ref);

                IF @p_has_tags = 1
                    INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
                    SELECT
                        4 /* EntityKind.Job */,
                        i.job_id,
                        t.tag_name,
                        t.tag_value,
                        t.tag_value_search
                    FROM @p_tags t
                    INNER JOIN @inserted i ON i.ordinal = t.ordinal;

                IF @laned = 0
                    INSERT INTO {{schema}}.jobs_state (
                        job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                        execution_number, failure_count, retention_until_utc,
                        modified_at_utc, version
                    )
                    SELECT
                        i.job_id,
                        r.ns_id,
                        10 /* JobStatus.Ready */,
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
                        -- A laned row enters Ready only as the first inserted row of its lane with no unfinished member already there;
                        -- every later one waits as Blocked.
                        UPDATE r
                        SET lane_head = 1
                        FROM @resolved r
                        INNER JOIN (
                            SELECT h.lane_id, MIN(h.lane_position) AS lane_position
                            FROM @resolved h
                            INNER JOIN @inserted i ON i.ordinal = h.ordinal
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
                                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                                )
                        );

                        -- Force nested loops so each foreign-key check seeks its parent row.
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
                                WHEN r.lane_id IS NULL OR r.lane_head = 1 THEN 10 /* JobStatus.Ready */
                                ELSE 15 /* JobStatus.Blocked */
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
GO

CREATE OR ALTER PROCEDURE {{schema}}.extend_worker_leases
    @p_leased_by_worker_id INT,
    @p_lease_ttl_seconds INT,
    @p_draining BIT,
    @p_executions NVARCHAR(MAX),
    @p_locks NVARCHAR(MAX),
    @p_recovery_interval_seconds INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @new_expiry DATETIME2(7) = DATEADD(SECOND, @p_lease_ttl_seconds, @now);
        DECLARE @namespace_id INT = (SELECT w.namespace_id FROM {{schema}}.workers w WHERE w.worker_id = @p_leased_by_worker_id);

        /* The status the heartbeat replaces is read so that a mark-dead that landed first is seen. */
        /* SQL Server takes it from the update itself. */
        DECLARE @replaced TABLE (worker_status_code TINYINT NOT NULL);

        UPDATE {{schema}}.workers
        SET
            last_seen_at_utc = @now,
            expires_at_utc = @new_expiry,
            -- A worker marked Dead through a database outage longer than its dead-after window is alive again the moment it
            -- heartbeats; Stopped stays Stopped.
            worker_status_code = CASE
                WHEN @p_draining = 1 AND worker_status_code IN (10 /* WorkerStatus.Active */, 200 /* WorkerStatus.Dead */)
                    THEN 80 /* WorkerStatus.Draining */
                WHEN worker_status_code = 200 /* WorkerStatus.Dead */ THEN 10 /* WorkerStatus.Active */
                ELSE worker_status_code
            END,
            modified_at_utc = @now,
            version = version + 1
        OUTPUT DELETED.worker_status_code INTO @replaced (worker_status_code)
        WHERE worker_id = @p_leased_by_worker_id;

        -- A worker marked Dead that heartbeats is alive again, and says so as its registration did.
        IF EXISTS (SELECT 1 FROM @replaced WHERE worker_status_code = 200 /* WorkerStatus.Dead */)
            INSERT INTO {{schema}}.events (event_code, created_at_utc, namespace_id, worker_id, entity_code, entity_id)
            VALUES (
                48 /* EventCode.WorkerStarted */, @now, @namespace_id, @p_leased_by_worker_id,
                7 /* EntityKind.Worker */, @p_leased_by_worker_id
            );

        -- SQL Server expands the held executions and lock holds, which arrive as JSON array text, once into keyed
        -- tables. A process can hold two executions of one job, or two holds on one lock, while a stale attempt unwinds.
        DECLARE @held TABLE (job_id BIGINT NOT NULL, execution_number BIGINT NOT NULL, PRIMARY KEY (job_id, execution_number));
        INSERT INTO @held (job_id, execution_number)
        SELECT job_id, execution_number
        FROM OPENJSON(@p_executions) WITH (job_id BIGINT '$.job_id', execution_number BIGINT '$.execution_number');

        DECLARE @lock_held TABLE (
            lock_kind_code TINYINT NOT NULL,
            lock_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
            slot BIGINT NOT NULL,
            hold_token UNIQUEIDENTIFIER NOT NULL,
            PRIMARY KEY (lock_kind_code, lock_key, slot, hold_token)
        );
        INSERT INTO @lock_held (lock_kind_code, lock_key, slot, hold_token)
        SELECT lock_kind_code, lock_key, slot, hold_token
        FROM OPENJSON(@p_locks) WITH (
            lock_kind_code TINYINT '$.lock_kind_code',
            lock_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 '$.lock_key',
            slot BIGINT '$.slot',
            hold_token UNIQUEIDENTIFIER '$.hold_token'
        );

        /* Lock holds renew first. A renewed hold is answered by its token so a worker tells stale and current holds
           apart; a hold whose token moved is not answered, and the attempt that relied on it stops. */
        /* AcquireLock fences jobs_state -> locks and jobs_state below uses READPAST, so the two never deadlock. */
        DECLARE @lock_renewed TABLE (hold_token UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);
        UPDATE k
        SET expires_at_utc = @new_expiry
        OUTPUT INSERTED.hold_token INTO @lock_renewed (hold_token)
        FROM {{schema}}.locks k WITH (FORCESEEK)
        INNER JOIN @lock_held h
            ON
                k.namespace_id = @namespace_id
                AND h.lock_kind_code = k.lock_kind_code
                AND h.lock_key = k.lock_key
                AND h.slot = k.slot
                AND h.hold_token = k.hold_token;

        /* Push the held executions' leases forward. Only a row this worker still leases at the execution the process
           holds is answered, so a row the process lost lapses and recovery takes it. Deliberately no version bump: a
           lease refresh is not a claim-generation change. */
        /* SQL Server reads the held rows first so the update locks base rows only, never an index key;
           complete_executions locks in the other order. */
        /* A row another transaction holds is skipped and answered unrenewed, so the read never waits; only a row read
           that no longer matches goes unanswered, which stops its attempt (docs/sql-internals.md). */
        DECLARE @seen TABLE (
            job_id BIGINT NOT NULL,
            execution_number BIGINT NOT NULL,
            matched BIT NOT NULL,
            PRIMARY KEY (job_id, execution_number)
        );
        INSERT INTO @seen (job_id, execution_number, matched)
        SELECT
            h.job_id,
            h.execution_number,
            CASE
                WHEN r.execution_number = h.execution_number
                    AND r.leased_by_worker_id = @p_leased_by_worker_id
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    THEN 1
                ELSE 0
            END
        FROM @held h
        INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, READCOMMITTEDLOCK, READPAST) ON r.job_id = h.job_id;

        -- A row another transaction holds is skipped and reported unrenewed, so the renewal never waits
        -- (docs/sql-internals.md, "Explicit exceptions and maintenance").
        DECLARE @renewed TABLE (job_id BIGINT NOT NULL, execution_number BIGINT NOT NULL, PRIMARY KEY (job_id, execution_number));
        UPDATE r
        SET lease_expires_at_utc = @new_expiry
        OUTPUT INSERTED.job_id, INSERTED.execution_number INTO @renewed (job_id, execution_number)
        FROM {{schema}}.jobs_state r WITH (INDEX(pk_jobs_state), FORCESEEK, UPDLOCK, ROWLOCK, READPAST)
        INNER JOIN @seen m ON m.job_id = r.job_id AND m.execution_number = r.execution_number AND m.matched = 1
        WHERE
            r.leased_by_worker_id = @p_leased_by_worker_id
            AND r.job_status_code = 50 /* JobStatus.Executing */;

        /* Takes the namespace's recovery pass when it is due, moving the next one an interval out; this worker runs it. */
        /* A namespace row another transaction holds is skipped, so the heartbeat never waits on it. */
        DECLARE @recovery_claimed BIT = 0;
        IF @p_recovery_interval_seconds IS NOT NULL
            BEGIN
                UPDATE n
                SET recovery_due_at_utc = DATEADD(SECOND, @p_recovery_interval_seconds, @now)
                FROM {{schema}}.namespaces n WITH (UPDLOCK, ROWLOCK, READPAST)
                WHERE n.namespace_id = @namespace_id AND (n.recovery_due_at_utc IS NULL OR n.recovery_due_at_utc <= @now);
                SET @recovery_claimed = CASE WHEN @@ROWCOUNT > 0 THEN 1 ELSE 0 END;
            END;

        SELECT
            CAST(NULL AS BIGINT) AS job_id,
            CAST(NULL AS BIGINT) AS execution_number,
            l.hold_token,
            CAST(1 AS BIT) AS renewed,
            CAST(NULL AS DATETIME2(3)) AS definitions_modified_at_utc,
            CAST(0 AS BIT) AS recovery_claimed
        FROM @lock_renewed l
        UNION ALL
        SELECT
            h.job_id,
            h.execution_number,
            CAST(NULL AS UNIQUEIDENTIFIER),
            CAST(CASE WHEN n.job_id IS NULL THEN 0 ELSE 1 END AS BIT),
            CAST(NULL AS DATETIME2(3)),
            CAST(0 AS BIT)
        FROM @held h
        LEFT JOIN @seen s ON s.job_id = h.job_id AND s.execution_number = h.execution_number
        LEFT JOIN @renewed n ON n.job_id = h.job_id AND n.execution_number = h.execution_number
        WHERE s.job_id IS NULL OR s.matched = 1
        UNION ALL
        /* The namespace's newest definition change: the worker re-reads its catalog only when it moves. */
        /* On SQL Server a definition another transaction holds is skipped, which at worst delays that re-read by one
           beat. */
        SELECT
            CAST(NULL AS BIGINT) AS job_id,
            CAST(NULL AS BIGINT) AS execution_number,
            CAST(NULL AS UNIQUEIDENTIFIER) AS hold_token,
            CAST(0 AS BIT) AS renewed,
            MAX(d.modified_at_utc) AS definitions_modified_at_utc,
            @recovery_claimed AS recovery_claimed
        FROM {{schema}}.definitions d WITH (FORCESEEK, READCOMMITTEDLOCK, READPAST)
        WHERE d.namespace_id = @namespace_id;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE {{schema}}.raise_job_signal
    @p_job_id BIGINT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_value_format_id TINYINT,
    @p_value VARBINARY(MAX),
    @p_event_message NVARCHAR(512),
    @p_actor NVARCHAR(128),
    @p_details_format_id TINYINT,
    @p_details VARBINARY(MAX),
    @p_child_job_ref UNIQUEIDENTIFIER,
    @p_child_status TINYINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @existing TINYINT;
        DECLARE @fmt TINYINT;
        DECLARE @val VARBINARY(MAX);
        DECLARE @due DATETIME2(3);
        DECLARE @expired BIT = 0;
        DECLARE @message NVARCHAR(512);
        DECLARE @landing NVARCHAR(512);
        DECLARE
            @from_status TINYINT, @namespace_id INT, @lineage_root_job_id BIGINT,
            @definition_id INT, @tenant_id INT, @execution_number BIGINT, @event_recording TINYINT;

        -- SQL Server takes the checkpoint's own lock first, as wait_job_signal names it (docs/sql-internals.md, "Step,
        -- checkpoint and rate locks").
        DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':', @p_checkpoint_kind_code, N':', @p_checkpoint_name);
        DECLARE @checkpoint_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
        IF @checkpoint_lock_result < 0
            THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;

        -- The job's row comes before its checkpoint's in every path, a restart and the retention purge included
        -- (docs/sql-internals.md, "Step, checkpoint and rate locks").
        SELECT
            @from_status = r.job_status_code,
            @namespace_id = j.namespace_id,
            @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
            @definition_id = j.definition_id,
            @tenant_id = j.tenant_id,
            @execution_number = r.execution_number,
            @event_recording = j.event_recording_code
        FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
        INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        OPTION (FORCE ORDER, LOOP JOIN);

        SELECT @existing = checkpoint_status_code, @fmt = value_format_id, @val = value, @due = due_at_utc
        FROM {{schema}}.checkpoints WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

        IF @from_status IS NULL
            BEGIN

                SELECT
                    CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                    CAST(NULL AS TINYINT) AS status;
                GOTO Finish;
            END;

        -- A finished job takes no signal, but a raise repeating the value it holds is already in state, whenever it
        -- comes. It still takes a child's latch, which a restart of it reads, and is not woken.
        IF
            @from_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            AND @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
            BEGIN

                SELECT
                    CAST(
                        CASE
                            WHEN
                                @existing = 110 /* CheckpointStatus.Set */
                                AND @fmt = @p_value_format_id
                                AND (
                                    (@val IS NULL AND @p_value IS NULL)
                                    OR (DATALENGTH(@val) = DATALENGTH(@p_value) AND @val = @p_value)
                                )
                                THEN 6 /* ControlAction.AlreadyInState */
                            ELSE 3 /* ControlAction.Rejected */
                        END AS TINYINT
                    ) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        -- A child latch for an outcome the child no longer holds writes nothing: the child was restarted since, and its
        -- next landing raises the latch itself. A purged child has no row, and its latch is raised.
        IF @p_child_job_ref IS NOT NULL AND EXISTS (
            SELECT 1
            FROM {{schema}}.jobs cj
            INNER JOIN {{schema}}.jobs_state c ON c.job_id = cj.job_id
            WHERE cj.job_ref = @p_child_job_ref AND c.job_status_code <> @p_child_status)
            BEGIN
                SELECT
                    CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        /* First raise wins: a signal never changes once raised, so a repeat writes nothing. The same value again is
           already in state; another value, or a raise past the wait's deadline, settled Expired or still Pending, is
           rejected: the deadline is the cutoff, not the job's next entry. */
        /* A child's latch is exempt, since a restarted child lands again. */
        /* SQL Server compares the lengths too, so trailing zero bytes never match. */
        IF
            @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
            AND (
                @existing IN (110 /* CheckpointStatus.Set */, 150 /* CheckpointStatus.Expired */)
                OR (@existing = 10 /* CheckpointStatus.Pending */ AND @due <= @now)
            )
            BEGIN
                SELECT
                    CAST(
                        CASE
                            WHEN
                                @existing = 110 /* CheckpointStatus.Set */
                                AND @fmt = @p_value_format_id
                                AND (
                                    (@val IS NULL AND @p_value IS NULL)
                                    OR (DATALENGTH(@val) = DATALENGTH(@p_value) AND @val = @p_value)
                                )
                                THEN 6 /* ControlAction.AlreadyInState */
                            ELSE 3 /* ControlAction.Rejected */
                        END AS TINYINT
                    ) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        -- No revival: an Expired latch already resolved the wait TimedOut, so a late child latch writes no value and
        -- releases no job. The landing still happened, so it is still recorded: the event below carries a message saying
        -- why it changed nothing, and the verb reports the job's unchanged status.
        SET @expired = CASE WHEN @existing = 150 /* CheckpointStatus.Expired */ THEN 1 ELSE 0 END;
        -- A child's landing names the child as its parent named it, and how it ended; one with no name, or purged, by
        -- its ref.
        DECLARE @child_ref VARCHAR(36) = 'job_' + LOWER(REPLACE(CONVERT(CHAR(36), @p_child_job_ref), '-', ''));
        SET @landing = COALESCE(
            @p_event_message,
            N'Child '
            + COALESCE(
                (SELECT N'''' + c.idempotency_key COLLATE DATABASE_DEFAULT + N'''' FROM {{schema}}.jobs c WHERE c.job_ref = @p_child_job_ref),
                @child_ref
            )
            + N' '
            + CASE @p_child_status
                WHEN 100 /* JobStatus.Succeeded */ THEN N'succeeded'
                WHEN 200 /* JobStatus.Failed */ THEN N'failed'
                ELSE N'cancelled'
            END + N'.'
        );
        SET @message = CASE
            WHEN @expired = 1
                THEN LEFT(COALESCE(@landing + N' ', N'') + N'Signal not applied: the wait had already expired.', 512)
            ELSE @landing
        END;

        IF @expired = 0
            BEGIN
                IF @existing IS NULL
                    INSERT INTO {{schema}}.checkpoints (
                        job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
                        execution_number, created_at_utc, modified_at_utc, version
                    )
                    VALUES (
                        @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name, 110 /* CheckpointStatus.Set */,
                        @p_value_format_id, @p_value, NULL, @now, @now, 0
                    );
                ELSE
                    UPDATE {{schema}}.checkpoints
                    SET
                        checkpoint_status_code = 110 /* CheckpointStatus.Set */,
                        value_format_id = @p_value_format_id,
                        value = @p_value,
                        execution_number = NULL,
                        modified_at_utc = @now,
                        version = version + 1
                    WHERE
                        job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;
            END

        -- The raise names what was raised: a signal by its name, a child's latch by the child's ref and how it ended.
        -- That it released the job is the reason of the job.resumed beside it. A signal's name is dotted kebab ASCII.
        DECLARE @details VARBINARY(MAX) = CAST('{"signal":"' + @p_checkpoint_name + '"}' AS VARBINARY(MAX));
        IF @p_child_job_ref IS NOT NULL
            SET @details = CAST(
                '{"child":"' + @child_ref + '","status":"'
                + CASE @p_child_status
                    WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                    WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                    ELSE 'cancelled'
                END
                + '"}'
                AS VARBINARY(MAX)
            );

        IF @event_recording = 20 /* EventRecording.Audit */
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                event_message, actor, details_format_id, details
            )
            VALUES (
                22 /* EventCode.JobSignalRaised */, @now, @namespace_id,
                4 /* EntityKind.Job */, @p_job_id,
                @definition_id, @tenant_id, @lineage_root_job_id,
                @execution_number,
                @message, @p_actor,
                CASE WHEN @details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                @details
            );

        -- Only the checkpoint the job waits on releases it; any other raise is stored for the wait that will read it.
        IF @from_status = 20 /* JobStatus.Suspended */ AND @existing = 10 /* CheckpointStatus.Pending */
            BEGIN
                UPDATE {{schema}}.jobs_state
                SET
                    job_status_code = 10 /* JobStatus.Ready */,
                    next_run_at_utc = @now,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id;

                IF @event_recording = 20 /* EventRecording.Audit */
                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        event_message, actor, details_format_id, details
                    )
                    VALUES (
                        20 /* EventCode.JobResumed */, @now, @namespace_id,
                        4 /* EntityKind.Job */, @p_job_id,
                        @definition_id, @tenant_id, @lineage_root_job_id,
                        @execution_number,
                        @landing, @p_actor, @p_details_format_id, @p_details
                    );

                SELECT
                    CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
                    CAST(10 /* JobStatus.Ready */ AS TINYINT) AS status;
                GOTO Finish;
            END

        SELECT
            CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
            @from_status AS status;

    Finish:

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE {{schema}}.reclaim_stuck_jobs
    @p_namespace_id INT,
    @p_batch_size INT,
    @p_after_worker_id INT,
    @p_after_job_id BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        -- The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"): a reclaim
        -- settles firings as a completion does, so it waits out a registration, a retire, an override or a suspension.
        DECLARE @lock_result INT;
        DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));
        EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Shared', 'Transaction', -1;
        IF @lock_result < 0
            THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();

        DECLARE
            @reclaimed TABLE
            (
                job_id BIGINT NOT NULL PRIMARY KEY,
                namespace_id INT NOT NULL,
                execution_number BIGINT NOT NULL,
                lineage_root_job_id BIGINT NOT NULL,
                definition_id INT NOT NULL,
                tenant_id INT NULL,
                worker_id INT NOT NULL,
                to_status_code TINYINT NOT NULL,
                event_recording_code TINYINT NOT NULL,
                parent_job_id BIGINT NULL,
                job_ref UNIQUEIDENTIFIER NOT NULL,
                schedule_id INT NULL
            );

        /* A pass visits at most 1,000 of the namespace's lanes from a random id between its lowest and highest lane id,
           with wrap, seeks each head, and repairs at most 100 stranded ones in visiting order; a stranded lane's first
           unfinished member by position is Blocked. Every lane is visited eventually. */
        /* SQL Server seeks each head through ix_jobs_state_lane, named because a small jobs_state table tempts a scan
           (docs/sql-internals.md, "Lane lock order"). */
        DECLARE @window TABLE (ord INT IDENTITY (1, 1) PRIMARY KEY, lane_id BIGINT NOT NULL);
        DECLARE @stranded TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @repaired TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @min_lane BIGINT, @max_lane BIGINT, @start_lane BIGINT, @window_count INT;
        -- The walk skips a lane or member another transaction holds: the repair re-reads each lane under its lock.
        SET @min_lane = (
            SELECT MIN(l.lane_id)
            FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
            WHERE l.namespace_id = @p_namespace_id
        );
        SET @max_lane = (
            SELECT MAX(l.lane_id)
            FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
            WHERE l.namespace_id = @p_namespace_id
        );
        IF @max_lane IS NOT NULL
            BEGIN
                SET @start_lane = @min_lane + CAST(FLOOR(RAND(CHECKSUM(NEWID())) * (@max_lane - @min_lane + 1)) AS BIGINT);
                INSERT INTO @window (lane_id)
                SELECT TOP (1000) l.lane_id
                FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
                WHERE l.namespace_id = @p_namespace_id AND l.lane_id >= @start_lane
                ORDER BY l.lane_id;
                SET @window_count = @@ROWCOUNT;
                INSERT INTO @window (lane_id)
                SELECT TOP (1000 - @window_count) l.lane_id
                FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
                WHERE l.namespace_id = @p_namespace_id AND l.lane_id < @start_lane
                ORDER BY l.lane_id;

                INSERT INTO @stranded (lane_id)
                SELECT TOP (100) w.lane_id
                FROM @window w
                CROSS APPLY (
                    SELECT TOP (1) m.job_status_code
                    FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
                    WHERE
                        m.lane_id = w.lane_id
                        AND m.lane_id IS NOT NULL
                        AND m.job_status_code IN (
                            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                            30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                        )
                    ORDER BY m.lane_position
                ) h
                WHERE
                    h.job_status_code = 15 /* JobStatus.Blocked */
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
                        WHERE
                            o.lane_id = w.lane_id
                            AND o.lane_id IS NOT NULL
                            AND o.job_status_code IN (
                                10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                                50 /* JobStatus.Executing */
                            )
                    )
                ORDER BY w.ord;
            END;

        /* At most one batch of stuck rows a call, in the in-flight index's order after the cursor
           (ReclaimStuckJobsCommand.BatchSize). */
        /* They are read through the filtered ix_jobs_state_worker_inflight without holding locks, and only those rows
           are locked below, by primary key: the index is shared by every namespace, so holding its keys would make
           another namespace's sweep skip its own rows under READPAST. */
        DECLARE @stuck TABLE (job_id BIGINT NOT NULL PRIMARY KEY, lane_id BIGINT NULL, worker_id INT NOT NULL);
        INSERT INTO @stuck (job_id, lane_id, worker_id)
        SELECT TOP (@p_batch_size) r.job_id, r.lane_id, r.leased_by_worker_id
        FROM {{schema}}.jobs_state r WITH (READPAST, FORCESEEK (ix_jobs_state_worker_inflight (leased_by_worker_id)))
        WHERE
            r.job_status_code = 50 /* JobStatus.Executing */
            -- ix_jobs_state_worker_inflight's filter restated: a partial index serves only a query that states it.
            AND r.leased_by_worker_id IS NOT NULL
            AND r.lease_expires_at_utc < @now
            AND r.namespace_id = @p_namespace_id
            -- The first bound is what the seek starts from; the second passes the cursor's own worker's earlier jobs.
            AND r.leased_by_worker_id >= @p_after_worker_id
            AND (r.leased_by_worker_id > @p_after_worker_id OR r.job_id > @p_after_job_id)
        ORDER BY r.leased_by_worker_id, r.job_id;

        /* Lock order: the stuck rows' lanes and the stranded lanes in id order, then the jobs_state rows
           (docs/sql-internals.md, "Lane lock order"). A lane another transaction holds is skipped, and its stuck rows
           and repair wait for a later pass. */
        /* SQL Server locks them one UPDLOCK seek at a time. */
        DECLARE @candidates TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        INSERT INTO @candidates (lane_id)
        SELECT k.lane_id
        FROM @stuck k
        WHERE k.lane_id IS NOT NULL
        UNION
        SELECT s.lane_id
        FROM @stranded s;

        DECLARE @lanes TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @lane_cursor BIGINT = 0, @lane_next BIGINT, @lane_locked BIGINT;
        WHILE 1 = 1
            BEGIN
                SET @lane_next = NULL;
                SELECT TOP (1) @lane_next = c.lane_id
                FROM @candidates c
                WHERE c.lane_id > @lane_cursor
                ORDER BY c.lane_id;

                IF @lane_next IS NULL
                    BREAK;

                SET @lane_locked = NULL;
                SELECT @lane_locked = l.lane_id
                FROM {{schema}}.lanes l WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE l.lane_id = @lane_next;

                IF @lane_locked IS NOT NULL
                    INSERT INTO @lanes (lane_id) VALUES (@lane_locked);

                SET @lane_cursor = @lane_next;
            END;

        /* Each worker a stuck row names is stamped as its Orphaned event is written, so the purge keeps it while that
           event lasts. */
        /* The stamp is that event's instant. Workers lock before any jobs_state row, the order the heartbeat takes them. */
        UPDATE w
        SET
            modified_at_utc = @now,
            version = w.version + 1
        FROM {{schema}}.workers w WITH (FORCESEEK, ROWLOCK)
        INNER JOIN (
            SELECT DISTINCT k.worker_id
            FROM @stuck k
            WHERE
                k.lane_id IS NULL
                OR k.lane_id IN (SELECT e.lane_id FROM @lanes e)
        ) s ON s.worker_id = w.worker_id;

        -- The walk read without locks, so each stranded lane is re-read under its lock and repaired only when its first
        -- unfinished member by position is still Blocked and no member runs.
        UPDATE r
        SET
            job_status_code = 10 /* JobStatus.Ready */,
            next_run_at_utc = CASE WHEN r.next_run_at_utc > @now THEN r.next_run_at_utc ELSE @now END,
            modified_at_utc = @now,
            version = r.version + 1
        OUTPUT INSERTED.job_id INTO @repaired (job_id)
        FROM @stranded s
        INNER JOIN @lanes e ON e.lane_id = s.lane_id
        CROSS APPLY (
            SELECT TOP (1) m.job_id, m.job_status_code
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                m.lane_id = s.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
        ) h
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = h.job_id
        WHERE
            h.job_status_code = 15 /* JobStatus.Blocked */
            AND r.job_status_code = 15 /* JobStatus.Blocked */
            AND NOT EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                WHERE
                    o.lane_id = s.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            execution_number,
            event_message,
            details_format_id,
            details
        )
        SELECT
            20 /* EventCode.JobResumed */,
            @now,
            j.namespace_id,
            4 /* EntityKind.Job */,
            j.job_id,
            j.definition_id,
            j.tenant_id,
            COALESCE(j.lineage_root_job_id, j.job_id),
            r.execution_number,
            N'Lane had no live head; crash recovery released its lowest Blocked member.',
            1 /* JobPayloadFormat.Json */,
            CAST('{"reason":"lane-repaired"}' AS VARBINARY(MAX))
        FROM @repaired x
        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = x.job_id
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = x.job_id;

        WITH stuck AS (
            SELECT
                r.job_id,
                -- Saturates at 32767, the ceiling WorkerFinalizer.FailureCountCeiling names; registration caps MaxAttempts
                -- there.
                CASE WHEN r.failure_count >= 32767 THEN 32767 ELSE r.failure_count + 1 END AS new_failure_count,
                jd.max_attempts_effective AS max_attempts,
                jd.retention_seconds_effective AS retention_seconds,
                -- The job was parked on THIS checkpoint: the suspend copied its due into next_run_at_utc, so the equality names
                -- the wait this attempt woke for, and an unbounded wait (NULL due) matches nothing. Expired by this attempt: a
                -- later one replays past it and is charged.
                CASE WHEN EXISTS (
                    SELECT 1
                    FROM {{schema}}.checkpoints c WITH (FORCESEEK)
                    WHERE
                        c.job_id = r.job_id
                        AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                        AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */
                        AND c.due_at_utc = r.next_run_at_utc
                        AND c.execution_number = r.execution_number
                ) THEN 1 ELSE 0 END AS wait_resolved,
                -- A slot's spent budget returns it to Idle with its firing settled Failed, never to Failed itself.
                CASE WHEN j.job_kind_code = 20 /* JobKind.Permanent */ THEN 1 ELSE 0 END AS is_slot
            FROM @stuck k
            INNER JOIN {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = k.job_id
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id
            INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
            WHERE
                r.job_status_code = 50 /* JobStatus.Executing */
                AND r.leased_by_worker_id IS NOT NULL
                AND r.lease_expires_at_utc < @now
                AND r.namespace_id = @p_namespace_id
                AND (r.lane_id IS NULL OR r.lane_id IN (SELECT e.lane_id FROM @lanes e))
        )

        -- Budget-neutral for a resolved wait: the surviving path would have ended this attempt at no cost, so the job
        -- goes back to Suspended on the same past deadline, unclaimed and uncharged, and the replay lands whatever
        -- outcome the waiting overload chooses.
        UPDATE r
        SET
            job_status_code = CASE
                WHEN s.wait_resolved = 1
                    THEN 20 /* JobStatus.Suspended */
                WHEN s.new_failure_count >= s.max_attempts
                    THEN CASE WHEN s.is_slot = 1 THEN 40 /* JobStatus.Idle */ ELSE 200 /* JobStatus.Failed */ END
                ELSE 10  /* JobStatus.Ready */
            END,
            failure_count = CASE
                WHEN s.wait_resolved = 1
                    THEN r.failure_count
                ELSE s.new_failure_count
            END,
            next_run_at_utc = CASE
                WHEN s.wait_resolved = 1
                    THEN r.next_run_at_utc
                WHEN s.new_failure_count >= s.max_attempts
                    THEN NULL
                ELSE @now
            END,
            leased_by_worker_id = NULL,
            lease_expires_at_utc = NULL,
            retention_until_utc = CASE
                WHEN s.wait_resolved = 0 AND s.is_slot = 0 AND s.new_failure_count >= s.max_attempts
                    THEN DATEADD(SECOND, s.retention_seconds, @now)
                ELSE r.retention_until_utc
            END,
            modified_at_utc = @now,
            version = r.version + 1
        OUTPUT
            INSERTED.job_id, j.namespace_id, INSERTED.execution_number,
            COALESCE(j.lineage_root_job_id, j.job_id), j.definition_id, j.tenant_id, DELETED.leased_by_worker_id,
            INSERTED.job_status_code, j.event_recording_code,
            j.parent_job_id, j.job_ref, j.schedule_id
        INTO
            @reclaimed (
                job_id, namespace_id, execution_number, lineage_root_job_id,
                definition_id, tenant_id, worker_id, to_status_code, event_recording_code, parent_job_id,
                job_ref, schedule_id
            )
        -- FORCESEEK keeps this update on a key seek instead of a lock-escalating scan of jobs_state; see
        -- docs/sql-internals.md.
        FROM {{schema}}.jobs_state r WITH (FORCESEEK)
        INNER JOIN stuck s ON s.job_id = r.job_id
        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id;

        -- An orphaned attempt that spent the budget is the job failing for good; any other lands Ready or back on its
        -- wait. Every recording level records it in this transaction, so the projector meets every lease-loss transition
        -- it alerts on.
        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            worker_id,
            execution_number,
            event_message,
            details_format_id,
            details
        )
        SELECT
            CASE WHEN to_status_code = 200 /* JobStatus.Failed */ THEN 13 /* EventCode.JobFailed */ ELSE 10 /* EventCode.JobExecutionOrphaned */ END,
            @now,
            namespace_id,
            4 /* EntityKind.Job */,
            job_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            worker_id,
            execution_number,
            -- Suspended is reachable only through the resolved-wait arm above, so the landed status is what tells the two
            -- messages apart.
            CASE WHEN to_status_code = 20 /* JobStatus.Suspended */
                THEN N'Worker lease expired while an expired wait was resolving; re-armed on the same deadline with no attempt charged.'
                ELSE N'Worker lease expired; reclaimed by crash recovery.'
            END,
            1 /* JobPayloadFormat.Json */,
            CAST(
                CASE to_status_code
                    WHEN 200 /* JobStatus.Failed */ THEN '{"reason":"lease-expired"}'
                    WHEN 40 /* JobStatus.Idle */ THEN '{"reason":"lease-expired","to":"idle"}'
                    WHEN 20 /* JobStatus.Suspended */ THEN '{"reason":"lease-expired","to":"suspended"}'
                    ELSE '{"reason":"lease-expired","to":"ready"}'
                END AS VARBINARY(MAX)
            )
        FROM @reclaimed;

        DECLARE @settled TABLE (job_id BIGINT NOT NULL PRIMARY KEY, schedule_id INT NULL);
        DECLARE @wake_schedules TABLE (schedule_id INT NOT NULL PRIMARY KEY);
        DECLARE @policy_schedules TABLE (
            schedule_id INT NOT NULL PRIMARY KEY,
            job_id BIGINT NOT NULL
        );
        DECLARE @schedule_locks TABLE (
            schedule_id INT NOT NULL PRIMARY KEY
        );
        DECLARE @policy_paused TABLE (
            schedule_id INT NOT NULL PRIMARY KEY,
            schedule_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
            job_id BIGINT NOT NULL
        );

        -- A lost attempt that spent the budget settles the firing Failed: a slot's, which wakes the members parked on
        -- the slot, or a charged root's, which releases its schedule's capacity.
        UPDATE cp
        SET
            checkpoint_status_code = 200 /* CheckpointStatus.Failed */,
            execution_number = NULL,
            modified_at_utc = @now,
            version = cp.version + 1
        OUTPUT INSERTED.job_id, r.schedule_id INTO @settled (job_id, schedule_id)
        FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
        INNER JOIN @reclaimed r ON r.job_id = cp.job_id
        WHERE
            cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
            AND cp.checkpoint_name = 'sys.firing'
            AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
            AND (r.to_status_code = 40 /* JobStatus.Idle */ OR (r.to_status_code = 200 /* JobStatus.Failed */ AND r.schedule_id IS NOT NULL));

        INSERT INTO @wake_schedules (schedule_id)
        SELECT DISTINCT js.schedule_id
        FROM @reclaimed r
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = r.job_id AND js.job_id IS NOT NULL
        WHERE r.to_status_code = 40 /* JobStatus.Idle */;

        -- A lost attempt that spent the budget is a firing that failed for good: the definition's firing failure policy
        -- applies as it does on a completion, pausing only the owning schedule for a per-occurrence root and the slot's
        -- schedules for a permanent slot.
        INSERT INTO @policy_schedules (schedule_id, job_id)
        SELECT js.schedule_id, r.job_id
        FROM @reclaimed r
        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = r.definition_id
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = r.job_id AND js.job_id IS NOT NULL
        WHERE
            r.to_status_code = 40 /* JobStatus.Idle */
            AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
            AND jd.definition_status_code = 10 /* DefinitionStatus.Active */;

        INSERT INTO @policy_schedules (schedule_id, job_id)
        SELECT js.schedule_id, f.job_id
        FROM (
            SELECT
                r.job_id, r.schedule_id,
                ROW_NUMBER() OVER (PARTITION BY r.schedule_id ORDER BY j.created_at_utc, r.job_id) AS rn
            FROM @reclaimed r
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id
            INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = r.definition_id
            WHERE
                r.to_status_code = 200 /* JobStatus.Failed */
                AND r.schedule_id IS NOT NULL
                AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
        ) f
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = f.schedule_id
        WHERE f.rn = 1;

        -- Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
        -- lock").
        INSERT INTO @schedule_locks (schedule_id)
        SELECT w.schedule_id FROM @wake_schedules w
        UNION
        SELECT x.schedule_id FROM @settled x WHERE x.schedule_id IS NOT NULL
        UNION
        SELECT p.schedule_id FROM @policy_schedules p;

        IF EXISTS (SELECT 1 FROM @schedule_locks)
            BEGIN
                DECLARE @lock_schedule_id INT = (SELECT MIN(k.schedule_id) FROM @schedule_locks k);
                DECLARE @schedule_state_lock INT;
                WHILE @lock_schedule_id IS NOT NULL
                    BEGIN
                        SELECT @schedule_state_lock = st.schedule_id
                        FROM {{schema}}.schedules_state st WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                        WHERE st.schedule_id = @lock_schedule_id;
                        SET @lock_schedule_id = (SELECT MIN(k.schedule_id) FROM @schedule_locks k WHERE k.schedule_id > @lock_schedule_id);
                    END;
            END

        IF EXISTS (SELECT 1 FROM @policy_schedules)
            BEGIN
                UPDATE js
                SET
                    schedule_status_code = 30 /* ScheduleStatus.Paused */,
                    paused_until_utc = NULL,
                    pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
                    modified_at_utc = @now,
                    version = js.version + 1
                OUTPUT INSERTED.schedule_id, INSERTED.schedule_name, p.job_id INTO @policy_paused (schedule_id, schedule_name, job_id)
                FROM @policy_schedules p
                INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = p.schedule_id
                WHERE js.schedule_status_code = 10 /* ScheduleStatus.Active */
                OPTION (FORCE ORDER, LOOP JOIN);

            END

        /* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
           wake). */
        UPDATE st
        SET
            outstanding_count = st.outstanding_count - k.released,
            next_evaluation_at_utc = CASE
                WHEN k.paused = 1 THEN NULL
                WHEN
                    (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                    OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                    THEN @now
                ELSE st.next_evaluation_at_utc
            END,
            evaluation_status_code = CASE
                WHEN
                    (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                    OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                    THEN 10 /* ScheduleEvaluationStatus.Scheduled */
                ELSE st.evaluation_status_code
            END,
            modified_at_utc = @now,
            version = st.version + 1
        FROM (
            SELECT u.schedule_id, SUM(u.released) AS released, MAX(u.paused) AS paused, MAX(u.slot_wake) AS slot_wake
            FROM (
                SELECT w.schedule_id, 0 AS released, 0 AS paused, 1 AS slot_wake
                FROM @wake_schedules w
                UNION ALL
                SELECT x.schedule_id, 1, 0, 0
                FROM @settled x
                WHERE x.schedule_id IS NOT NULL
                UNION ALL
                SELECT p.schedule_id, 0, 1, 0
                FROM @policy_paused p
            ) u
            GROUP BY u.schedule_id
        ) k
        INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = k.schedule_id
        WHERE
            k.released > 0
            OR k.paused = 1
            OR (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
        OPTION (FORCE ORDER, LOOP JOIN);

        IF EXISTS (SELECT 1 FROM @policy_paused)
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id, entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
            SELECT
                37 /* EventCode.SchedulePaused */, @now, r.namespace_id, 4 /* EntityKind.Job */, r.job_id,
                r.definition_id, r.tenant_id, r.lineage_root_job_id, r.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
                1 /* JobPayloadFormat.Json */, CONVERT(VARBINARY(MAX), '{"schedule":"' + p.schedule_name + '","reason":"firing-failed"}')
            FROM @policy_paused p
            INNER JOIN @reclaimed r ON r.job_id = p.job_id;

        /* A head reclaimed to Failed hands its lane to the first unfinished member by position when that member is
           Blocked and no member runs; a head re-armed Ready keeps its lane. */
        /* Promotion runs under the lane locks and re-reads each head rather than trusting the walk. */
        UPDATE r
        SET
            job_status_code = 10 /* JobStatus.Ready */,
            next_run_at_utc = CASE WHEN r.next_run_at_utc > @now THEN r.next_run_at_utc ELSE @now END,
            modified_at_utc = @now,
            version = r.version + 1
        FROM @lanes e
        CROSS APPLY (
            SELECT TOP (1) m.job_id, m.job_status_code
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                m.lane_id = e.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
        ) h
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = h.job_id
        WHERE
            h.job_status_code = 15 /* JobStatus.Blocked */
            AND r.job_status_code = 15 /* JobStatus.Blocked */
            AND NOT EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                WHERE
                    o.lane_id = e.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

        SELECT
            job_id,
            to_status_code AS to_status,
            parent_job_id,
            job_ref,
            CAST(0 AS TINYINT) AS lane_repaired,
            NULL AS after_worker_id
        FROM @reclaimed
        UNION ALL
        SELECT
            job_id,
            CAST(10 /* JobStatus.Ready */ AS TINYINT) AS to_status,
            NULL AS parent_job_id,
            NULL AS job_ref,
            CAST(1 AS TINYINT) AS lane_repaired,
            NULL AS after_worker_id
        FROM @repaired
        UNION ALL
        -- A full batch answers the last row it read, its job and its worker, so the next call reads on past it.
        SELECT
            b.job_id,
            NULL AS to_status,
            NULL AS parent_job_id,
            NULL AS job_ref,
            CAST(0 AS TINYINT) AS lane_repaired,
            b.worker_id AS after_worker_id
        FROM (SELECT TOP (1) k.job_id, k.worker_id FROM @stuck k ORDER BY k.worker_id DESC, k.job_id DESC) b
        WHERE (SELECT COUNT(*) FROM @stuck) = @p_batch_size;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE {{schema}}.record_job_step
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_step_name VARCHAR(128),
    @p_succeeded BIT,
    @p_result_format_id TINYINT,
    @p_result VARBINARY(MAX),
    @p_failure_message NVARCHAR(512),
    @p_version BIGINT,
    @p_reset_count BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @outcome SMALLINT;

        /* The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* SQL Server update-locks that row to the commit, before the step row. */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:record_job_step: the job is no longer executing this attempt.', 1;

        DECLARE @written INT;

        IF @p_version IS NULL
            BEGIN
                /* An ordinary step has no start row, and this one write stores its success: only while no row holds the name,
                   and while the job's reset count is the one the body began under. */
                /* One fenced write of the job holds the lock above at a time, a reset included, so both reads stand to the
                   commit. */
                INSERT INTO {{schema}}.steps (
                    job_id, step_name, step_status_code,
                    result_format_id, result, started_execution_number, recorded_execution_number,
                    created_at_utc, modified_at_utc, version
                )
                SELECT
                    @p_job_id, @p_step_name, 100 /* StepStatus.Succeeded */,
                    @p_result_format_id, @p_result, NULL, @p_execution_number,
                    @now, @now, 0
                WHERE
                    @p_reset_count = COALESCE((
                        SELECT c.version
                        FROM {{schema}}.checkpoints c
                        WHERE
                            c.job_id = @p_job_id
                            AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                            AND c.checkpoint_name = 'sys.reset'
                    ), 0)
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.steps s
                        WHERE s.job_id = @p_job_id AND s.step_name = @p_step_name
                    );

                SET @written = @@ROWCOUNT;
            END
        ELSE
            BEGIN
                -- Only an at-most-once body records a failure, and the failure ends the step Failed. The reset count is checked
                -- here too: a reset removes the row, and a later start of the name makes another at the same version.
                UPDATE {{schema}}.steps
                SET
                    step_status_code = CASE WHEN @p_succeeded = 1 THEN 100 /* StepStatus.Succeeded */ ELSE 200 /* StepStatus.Failed */ END,
                    result_format_id = @p_result_format_id,
                    result = @p_result,
                    failure_message = @p_failure_message,
                    recorded_execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE
                    job_id = @p_job_id
                    AND step_name = @p_step_name
                    AND version = @p_version
                    AND @p_reset_count = COALESCE((
                        SELECT c.version
                        FROM {{schema}}.checkpoints c
                        WHERE
                            c.job_id = @p_job_id
                            AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                            AND c.checkpoint_name = 'sys.reset'
                    ), 0);

                SET @written = @@ROWCOUNT;
            END

        IF @written = 0
            SET @outcome = 4 /* RecordJobStepOutcomeCode.StaleVersion */;
        ELSE IF @p_succeeded = 1
            SET @outcome = 1 /* RecordJobStepOutcomeCode.Succeeded */;
        ELSE
            SET @outcome = 3 /* RecordJobStepOutcomeCode.Failed */;

        SELECT @outcome AS outcome_code;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

-- GCRA that caps starts; the full contract is on Locks.ReserveRateAsync. The booking state hands each new job
-- the next free turn, and the start state allows a start once now reaches it less the lookback. A due job the
-- start state refuses keeps its turn row, moved to the instant the start state next allows.

/* The calls on one meter are serialized to the commit, and what a call books is always persisted before it
   admits anything. */
/* SQL Server takes the meter's own lock (docs/sql-internals.md, "Step, checkpoint and rate locks"); a range lock
   on a meter not yet stored would hold the gap the neighbouring meters fall in. */
/* The meter row and the job's turn row stay locked to the commit once read or inserted, so the sweep's READPAST
   delete skips them rather than races them. */


CREATE OR ALTER PROCEDURE {{schema}}.reserve_rate
    @p_namespace_id INT,
    @p_lock_key NVARCHAR(128),
    @p_job_id BIGINT,
    @p_rate_interval_ms INT,
    @p_rate_burst INT,
    @p_grace_seconds INT,
    @p_hold_token UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        -- SQL Server judges everything at the column's precision: a 7-digit reading rounds when it is stored, so a meter
        -- read back can sit half a millisecond ahead of an unrounded now and refuse a burst's last job. PostgreSQL and
        -- SQLite keep one precision in both places by construction.
        DECLARE @now DATETIME2(3);
        -- The lookback is how far behind now an idle meter is allowed to be, which is what hands out the burst: one
        -- interval short of a whole period, so the burst-th request lands on now and the next one waits.
        DECLARE @lookback_ms INT = (@p_rate_burst - 1) * @p_rate_interval_ms;
        DECLARE @booked DATETIME2(3);
        DECLARE @next_start DATETIME2(3);
        DECLARE @turn DATETIME2(3);
        DECLARE @has_turn BIT = 0;
        DECLARE @write_turn BIT = 0;
        DECLARE @moved BIT = 0;
        DECLARE @started BIT = 0;

        -- The meter's lock is held for the rest of the call, so every decision is made against one serialized meter and
        -- no instant is ever handed to two jobs. Schema, namespace id and a 128-character name fit the resource whole.
        DECLARE @meter_lock NVARCHAR(255) = CONCAT(N'{{schema}}.rate:', @p_namespace_id, N':', @p_lock_key);
        DECLARE @meter_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @meter_lock_result = sp_getapplock @meter_lock, 'Exclusive', 'Transaction', -1;
        IF @meter_lock_result < 0
            THROW 51205, 'ACTA:RATE_LOCK:The rate meter lock was not granted (deadlock victim or cancelled).', 1;

        SELECT @booked = b.expires_at_utc, @next_start = b.next_start_at_utc
        FROM {{schema}}.locks AS b WITH (UPDLOCK)
        WHERE
            b.namespace_id = @p_namespace_id
            AND b.lock_kind_code = 30 /* LockKind.Rate */
            AND b.lock_key = @p_lock_key
            AND b.slot = 0;

        -- The clock is read once the meter is locked, never when the call began: judged against a stale instant, every
        -- call a convoy on this meter delayed would be admitted together the moment the lock freed.
        SET @now = SYSUTCDATETIME();

        -- The booking state stores the next free turn plus the lookback, so the row's expiry is when an idle meter's
        -- bookings stop saying anything a missing one's would not. A missing meter starts both states at now.
        IF @booked IS NULL
            BEGIN
                SET @booked = @now;
                SET @next_start = @now;
                INSERT INTO {{schema}}.locks (
                    namespace_id,
                    lock_kind_code,
                    lock_key,
                    slot,
                    job_id,
                    expires_at_utc,
                    hold_token,
                    next_start_at_utc
                )
                VALUES (
                    @p_namespace_id,
                    30 /* LockKind.Rate */,
                    @p_lock_key,
                    0,
                    @p_job_id,
                    @now,
                    @p_hold_token,
                    @now
                );
            END;

        -- The job's turn is read under its row's lock, so a sweep holding it is waited out and then seen.
        SELECT @turn = DATEADD(SECOND, -@p_grace_seconds, t.expires_at_utc), @has_turn = 1
        FROM {{schema}}.locks AS t WITH (UPDLOCK)
        WHERE
            t.namespace_id = @p_namespace_id
            AND t.lock_kind_code = 40 /* LockKind.Turn */
            AND t.lock_key = @p_lock_key
            AND t.slot = @p_job_id;

        IF @has_turn = 0
            BEGIN
                -- A new job takes the next free turn from the booking state, which moves one interval on.
                IF @booked < @now
                    SET @booked = @now;
                SET @turn = DATEADD(MILLISECOND, -@lookback_ms, @booked);
                SET @booked = DATEADD(MILLISECOND, @p_rate_interval_ms, @booked);
                SET @moved = 1;
                SET @write_turn = 1;
            END;

        IF @turn <= @now
            BEGIN
                IF @now >= DATEADD(MILLISECOND, -@lookback_ms, @next_start)
                    BEGIN
                        IF @next_start < @now
                            SET @next_start = @now;
                        SET @next_start = DATEADD(MILLISECOND, @p_rate_interval_ms, @next_start);
                        SET @started = 1;
                        SET @moved = 1;
                    END
                ELSE
                    BEGIN
                        -- Refused at the start: the turn moves to the instant the start state next allows, and the booking state stays
                        -- where it is.
                        SET @turn = DATEADD(MILLISECOND, -@lookback_ms, @next_start);
                        SET @write_turn = 1;
                    END;
            END;

        -- The meter moves when a new job took a turn or a start was taken, and stays put for an early job and for a
        -- refusal.
        IF @moved = 1
            UPDATE {{schema}}.locks
            SET
                job_id = @p_job_id,
                expires_at_utc = @booked,
                hold_token = @p_hold_token,
                next_start_at_utc = @next_start
            WHERE
                namespace_id = @p_namespace_id
                AND lock_kind_code = 30 /* LockKind.Rate */
                AND lock_key = @p_lock_key
                AND slot = 0;

        IF @started = 1
            BEGIN
                -- A started job's turn is spent.
                IF @has_turn = 1
                    DELETE FROM {{schema}}.locks
                    WHERE
                        namespace_id = @p_namespace_id
                        AND lock_kind_code = 40 /* LockKind.Turn */
                        AND lock_key = @p_lock_key
                        AND slot = @p_job_id;

                SELECT @now AS resume_at_utc, CAST(1 AS INT) AS admitted, CAST(0 AS BIGINT) AS wait_ms;
            END
        ELSE
            BEGIN
                -- A job that waits holds its turn: a new job's, or a due one moved by a refusal. An early job's row is already
                -- right. The row expires a grace after its turn rather than on it, so the sweep never takes a turn a live job is
                -- still coming back for.
                IF @write_turn = 1
                    BEGIN
                        UPDATE {{schema}}.locks
                        SET
                            job_id = @p_job_id,
                            expires_at_utc = DATEADD(SECOND, @p_grace_seconds, @turn),
                            hold_token = @p_hold_token
                        WHERE
                            namespace_id = @p_namespace_id
                            AND lock_kind_code = 40 /* LockKind.Turn */
                            AND lock_key = @p_lock_key
                            AND slot = @p_job_id;

                        IF @@ROWCOUNT = 0
                            INSERT INTO {{schema}}.locks (
                                namespace_id,
                                lock_kind_code,
                                lock_key,
                                slot,
                                job_id,
                                expires_at_utc,
                                hold_token
                            )
                            VALUES (
                                @p_namespace_id,
                                40 /* LockKind.Turn */,
                                @p_lock_key,
                                @p_job_id,
                                @p_job_id,
                                DATEADD(SECOND, @p_grace_seconds, @turn),
                                @p_hold_token
                            );
                    END;

                -- The wait is measured on this clock so the caller never subtracts a host reading from a database one.
                SELECT @turn AS resume_at_utc, CAST(0 AS INT) AS admitted, DATEDIFF_BIG(MILLISECOND, @now, @turn) AS wait_ms;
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
GO

CREATE OR ALTER PROCEDURE {{schema}}.start_job_step
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_step_name VARCHAR(128),
    @p_at_most_once BIT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @outcome SMALLINT;
        DECLARE @version BIGINT;
        DECLARE @rfid TINYINT = 0;
        DECLARE @result VARBINARY(MAX) = NULL;
        DECLARE @rmsg NVARCHAR(512) = NULL;
        DECLARE @state TINYINT;
        DECLARE @started BIGINT;

        /* The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* SQL Server update-locks that row to the commit, which also serializes the starts of one step ("Step,
           checkpoint and rate locks"). */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:start_job_step: the job is no longer executing this attempt.', 1;

        SELECT
            @state = step_status_code,
            @version = version,
            @rfid = result_format_id,
            @result = result,
            @rmsg = failure_message,
            @started = started_execution_number
        FROM {{schema}}.steps WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND step_name = @p_step_name;

        IF @state IS NULL
            BEGIN
                INSERT INTO {{schema}}.steps (
                    job_id, step_name, step_status_code,
                    result_format_id, started_execution_number, recorded_execution_number,
                    created_at_utc, modified_at_utc, version
                )
                VALUES (
                    @p_job_id, @p_step_name, 10 /* StepStatus.Pending */,
                    0 /* JobPayloadFormat.None */, @p_execution_number, NULL,
                    @now, @now, 0
                );

                SET @outcome = 1 /* StartJobStepOutcomeCode.Invoke */;
                SET @version = 0;
                SET @started = @p_execution_number;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE IF @state = 100 /* StepStatus.Succeeded */
            BEGIN
                SET @outcome = 3 /* StartJobStepOutcomeCode.ReplaySuccess */;
                SET @rmsg = NULL;
            END
        ELSE IF @state = 200 /* StepStatus.Failed */
            BEGIN
                SET @outcome = 4 /* StartJobStepOutcomeCode.Failed */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
            END
        ELSE IF @state = 230 /* StepStatus.Interrupted */
            BEGIN
                -- Terminal at-most-once ambiguity from an earlier replay; re-throw consistently, no mutation.
                SET @outcome = 5 /* StartJobStepOutcomeCode.Interrupted */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE IF @p_at_most_once = 1
            BEGIN
                -- Pending step re-entered on replay under AtMostOnce: the worker died after start_job_step recorded the pending
                -- row but before record_job_step. Do not re-invoke; terminalize the row Interrupted (one transition, one version
                -- bump) and let the orchestration throw StepInterruptedException.
                UPDATE {{schema}}.steps
                SET
                    step_status_code = 230 /* StepStatus.Interrupted */,
                    failure_message = N'At-most-once step re-entered before completion; outcome unknown.',
                    recorded_execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND step_name = @p_step_name;

                SET @version = @version + 1;
                SET @outcome = 5 /* StartJobStepOutcomeCode.Interrupted */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE
            BEGIN
                -- An ordinary step with no success recorded runs again, its row unchanged.
                SET @outcome = 2 /* StartJobStepOutcomeCode.InvokeAgain */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END

        SELECT
            @outcome AS outcome_code,
            @version AS version,
            @rfid AS result_format_id,
            @result AS result,
            @rmsg AS failure_message,
            @started AS started_execution_number;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

/* Arbiter for one durable wait: Set wins even past the due, an overdue Pending flips to Expired, Expired replays
   TimedOut forever. */
/* SQL Server arbitrates holding the checkpoint's own lock, taken first. */
/* Arming is one-directional. A NULL due_at_utc is armed when the caller carries a bound (a length, or an
   instant: a group's stored deadline), so code redeployed with a bound can un-strand a wait suspended without
   one; a stored due is never overwritten, never extended, and never cleared by a subsequent unbounded call. */
/* Two first arrivals of one wait resolve against one row. */
/* SQL Server needs no re-read after a lost insert: the checkpoint's own lock (docs/sql-internals.md, "Step,
   checkpoint and rate locks") makes a concurrent first arrival wait and then read the winner's row, arriving at
   the same resolution instead of racing the insert. */
/* A checkpoint this call arms at or past its due is armed Expired, so a child landing after it cannot revive the
   wait, and the wait times out now. Only an instant can be due already: a length is positive, so a wait armed
   with one suspends once before it can expire. */
/* On SQL Server the arm is the last act of its branch, which is what suspends such a wait once. */
CREATE OR ALTER PROCEDURE {{schema}}.wait_job_signal
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_timeout_seconds INT = NULL,
    @p_due_at_utc DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @state TINYINT, @fmt TINYINT = 0;
        DECLARE @val VARBINARY(MAX) = NULL;
        DECLARE @due DATETIME2(3) = NULL;
        DECLARE @outcome SMALLINT;
        DECLARE @expired_due DATETIME2(3) = NULL;
        DECLARE @arm_due DATETIME2(3) = COALESCE(@p_due_at_utc, DATEADD(SECOND, @p_timeout_seconds, @now));
        DECLARE @arm_state TINYINT = CASE
            WHEN @arm_due <= @now THEN 150 /* CheckpointStatus.Expired */
            ELSE 10 /* CheckpointStatus.Pending */
        END;

        DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':', @p_checkpoint_kind_code, N':', @p_checkpoint_name);
        DECLARE @checkpoint_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
        IF @checkpoint_lock_result < 0
            THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;

        /* The wait changes the checkpoint only while this attempt holds the job's row (docs/sql-internals.md, "Execution
           fence"). */
        /* SQL Server update-locks that row to the commit, after the checkpoint lock. */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:wait_job_signal: the job is no longer executing this attempt.', 1;

        SELECT
            @state = checkpoint_status_code,
            @fmt = value_format_id,
            @val = value,
            @due = due_at_utc
        FROM {{schema}}.checkpoints WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

        IF @state = 110 /* CheckpointStatus.Set */
            BEGIN
                SET @outcome = 2 /* WaitJobSignalOutcomeCode.ContinueSet */;
            END
        ELSE IF @state = 150 /* CheckpointStatus.Expired */
            BEGIN
                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END
        ELSE IF @state = 10 /* CheckpointStatus.Pending */ AND @due IS NOT NULL AND @due <= @now
            BEGIN
                UPDATE {{schema}}.checkpoints
                SET
                    checkpoint_status_code = 150 /* CheckpointStatus.Expired */,
                    execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                SET @expired_due = @due;
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END
        ELSE
            BEGIN
                SET @outcome = 1 /* WaitJobSignalOutcomeCode.SuspendPending */;
                IF @state IS NULL
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, due_at_utc, value_format_id, value,
                            execution_number, created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name, @arm_state, @arm_due,
                            0 /* JobPayloadFormat.None */, NULL, @p_execution_number, @now, @now, 0
                        );
                        IF @arm_state = 150 /* CheckpointStatus.Expired */
                            BEGIN
                                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                                SET @expired_due = @arm_due;
                            END
                    END
                ELSE IF @state = 10 /* CheckpointStatus.Pending */ AND @due IS NULL AND @arm_due IS NOT NULL
                    BEGIN
                        UPDATE {{schema}}.checkpoints
                        SET
                            checkpoint_status_code = @arm_state,
                            due_at_utc = @arm_due,
                            execution_number = @p_execution_number,
                            modified_at_utc = @now,
                            version = version + 1
                        WHERE
                            job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name
                            AND checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                            AND due_at_utc IS NULL;
                        IF @arm_state = 150 /* CheckpointStatus.Expired */
                            BEGIN
                                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                                SET @expired_due = @arm_due;
                            END
                    END
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END

        -- An expiry this call made reaches the timeline, a child named as its parent named it; a replayed one does not.
        IF @expired_due IS NOT NULL
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                worker_id, execution_number,
                event_message, details_format_id, details
            )
            SELECT
                26 /* EventCode.JobWaitExpired */, @now, j.namespace_id,
                4 /* EntityKind.Job */, j.job_id,
                j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                @p_leased_by_worker_id, @p_execution_number,
                N'The wait for '
                + CASE
                    WHEN @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
                        THEN N'child ' + COALESCE(
                            N'''' + ch.idempotency_key COLLATE DATABASE_DEFAULT + N'''',
                            N'job_' + SUBSTRING(@p_checkpoint_name, 11, 32)
                        )
                    ELSE N'signal ''' + @p_checkpoint_name + N''''
                END + N' expired.',
                1 /* JobPayloadFormat.Json */,
                CAST(
                    '{"kind":"'
                    + CASE WHEN @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */ THEN 'child' ELSE 'signal' END
                    + '","name":"'
                    -- STRING_ESCAPE answers NVARCHAR, and the details are UTF-8 bytes: the cast names a UTF-8 collation, or a key
                    -- outside the database's code page is lost. It also writes a slash as \/, which the other providers do not, and
                    -- a map child's name holds one.
                    + CAST(
                        REPLACE(
                            STRING_ESCAPE(COALESCE(ch.idempotency_key COLLATE DATABASE_DEFAULT, @p_checkpoint_name), 'json'),
                            '\/',
                            '/'
                        ) COLLATE Latin1_General_100_BIN2_UTF8 AS VARCHAR(1024)
                    )
                    -- Only a child wait whose child is still stored carries its ref.
                    + COALESCE('","child":"job_' + LOWER(REPLACE(CONVERT(CHAR(36), ch.job_ref), '-', '')), '')
                    + '","dueAtUtc":"' + CONVERT(VARCHAR(23), @expired_due, 126) + 'Z"}'
                    AS VARBINARY(MAX)
                )
            FROM {{schema}}.jobs j
            LEFT JOIN {{schema}}.jobs ch
                ON
                    @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
                    AND ch.parent_job_id = j.job_id
                    /* A seek on the child's ref, the latch name's tail, so no sibling row is read. */
                    /* On SQL Server no sibling row's lock is waited on either. */
                    AND ch.job_ref = TRY_CAST(
                        SUBSTRING(@p_checkpoint_name, 11, 8) + '-' + SUBSTRING(@p_checkpoint_name, 19, 4) + '-'
                        + SUBSTRING(@p_checkpoint_name, 23, 4) + '-' + SUBSTRING(@p_checkpoint_name, 27, 4) + '-'
                        + SUBSTRING(@p_checkpoint_name, 31, 12) AS UNIQUEIDENTIFIER
                    )
            WHERE j.job_id = @p_job_id AND j.event_recording_code = 20 /* EventRecording.Audit */;

        SELECT
            @outcome AS outcome_code,
            @fmt AS value_format_id,
            @val AS value;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER VIEW {{schema}}.alerts_view AS
SELECT
    a.alert_id,
    a.alert_ref,
    ns.namespace_name,
    a.job_id,
    a.job_ref,
    j.definition_id,
    d.definition_name,
    CASE a.alert_severity_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'info' WHEN 20 THEN 'warning' WHEN 30 THEN 'error' WHEN 40 THEN 'critical' END AS alert_severity,
    a.alert_severity_code,
    CASE a.alert_kind_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'first-failure' WHEN 20 THEN 'threshold-reached' WHEN 30 THEN 'final-failure' WHEN 40 THEN 'manual' WHEN 50 THEN 'condition' END AS alert_kind,
    a.alert_kind_code,
    a.title,
    a.alert_message,
    a.channel_name,
    a.deduplication_key,
    a.occurrence_count,
    a.resolved_at_utc,
    a.acknowledged_at_utc,
    CASE a.delivery_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'pending' WHEN 20 THEN 'retrying' WHEN 100 THEN 'delivered' WHEN 150 THEN 'suppressed' WHEN 200 THEN 'failed' END AS delivery_status,
    a.delivery_status_code,
    a.retry_count,
    a.retry_after_utc,
    a.created_at_utc,
    a.modified_at_utc,
    a.version
FROM {{schema}}.alerts AS a
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = a.namespace_id
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = a.job_id
LEFT JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
GO

CREATE OR ALTER VIEW {{schema}}.calendars_view AS
SELECT
    c.calendar_id,
    ns.namespace_name,
    c.calendar_name,
    c.version,
    CASE c.calendar_role_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'occurrence' WHEN 20 THEN 'availability' END AS calendar_role,
    c.calendar_role_code,
    CASE
        WHEN
            c.definition_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, c.definition)
    END AS definition_text,
    c.content_hash,
    CASE c.calendar_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'draft' WHEN 20 THEN 'published' WHEN 150 THEN 'superseded' WHEN 240 THEN 'archived' END AS calendar_status,
    c.calendar_status_code,
    c.created_at_utc,
    c.published_at_utc,
    c.modified_at_utc
FROM {{schema}}.calendars AS c
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = c.namespace_id
GO

CREATE OR ALTER VIEW {{schema}}.checkpoints_view AS
SELECT
    c.job_id,
    j.job_ref,
    ns.namespace_name,
    d.definition_name,
    CASE c.checkpoint_kind_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'variable' WHEN 20 THEN 'signal' WHEN 30 THEN 'timer' WHEN 40 THEN 'progress' WHEN 50 THEN 'child' WHEN 60 THEN 'firing' WHEN 70 THEN 'reset' END AS checkpoint_kind,
    c.checkpoint_kind_code,
    c.checkpoint_name,
    CASE c.checkpoint_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'pending' WHEN 100 THEN 'succeeded' WHEN 110 THEN 'set' WHEN 120 THEN 'consumed' WHEN 150 THEN 'expired' WHEN 200 THEN 'failed' WHEN 220 THEN 'cancelled' END AS checkpoint_status,
    c.checkpoint_status_code,
    c.due_at_utc,
    CASE c.value_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', c.value_format_id)
    END AS value_format,
    CASE
        WHEN
            c.value_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, c.value)
    END AS value_text,
    c.execution_number,
    c.created_at_utc,
    c.modified_at_utc,
    c.version
FROM {{schema}}.checkpoints AS c
JOIN {{schema}}.jobs AS j ON j.job_id = c.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
GO

CREATE OR ALTER VIEW {{schema}}.definitions_view AS
SELECT
    d.definition_id,
    ns.namespace_name,
    d.definition_name,
    CASE d.definition_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'active' WHEN 240 THEN 'retired' END AS definition_status,
    d.definition_status_code,
    d.definition_hash,
    d.created_deployment_version,
    d.input_type_name,
    d.input_format_name,
    d.result_type_name,
    d.result_format_name,
    CASE d.tenant_requirement_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'optional' WHEN 20 THEN 'required' WHEN 30 THEN 'forbidden' END AS tenant_requirement,
    d.tenant_requirement_code,
    d.manifest,
    d.input_template_json,
    CASE d.job_priority_code_effective WHEN 0 THEN 'unspecified' WHEN 10 THEN 'bulk' WHEN 50 THEN 'normal' WHEN 70 THEN 'high' WHEN 90 THEN 'critical' WHEN 100 THEN 'realtime' END AS job_priority_effective,
    d.job_priority_code,
    d.job_priority_code_override,
    d.job_priority_code_effective,
    d.max_attempts,
    d.max_attempts_override,
    d.max_attempts_effective,
    d.concurrency_limit,
    d.concurrency_limit_override,
    d.concurrency_limit_effective,
    d.rate_limit,
    d.rate_limit_override,
    d.rate_limit_effective,
    d.rate_name,
    d.lane_name,
    d.backoff,
    d.backoff_override,
    d.backoff_effective,
    d.execution_timeout_seconds,
    d.execution_timeout_seconds_override,
    d.execution_timeout_seconds_effective,
    d.deadline_seconds,
    d.deadline_seconds_override,
    d.deadline_seconds_effective,
    CASE d.deadline_behavior_code_effective WHEN 0 THEN 'unspecified' WHEN 10 THEN 'strict' WHEN 20 THEN 'advisory' END AS deadline_behavior_effective,
    d.deadline_behavior_code,
    d.deadline_behavior_code_override,
    d.deadline_behavior_code_effective,
    d.retention_seconds,
    d.retention_seconds_override,
    d.retention_seconds_effective,
    CASE d.event_recording_code_effective WHEN 0 THEN 'unspecified' WHEN 10 THEN 'failures' WHEN 20 THEN 'audit' END AS event_recording_effective,
    d.event_recording_code,
    d.event_recording_code_override,
    d.event_recording_code_effective,
    CASE d.alert_profile_code_effective WHEN 0 THEN 'unspecified' WHEN 10 THEN 'none' WHEN 20 THEN 'on-failure' WHEN 30 THEN 'info' WHEN 40 THEN 'on-final-failure' WHEN 50 THEN 'critical' END AS alert_profile_effective,
    d.alert_profile_code,
    d.alert_profile_code_override,
    d.alert_profile_code_effective,
    CASE d.firing_failure_policy_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'continue' WHEN 20 THEN 'pause' END AS firing_failure_policy,
    d.firing_failure_policy_code,
    CASE d.scheduled_delivery_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'permanent' WHEN 20 THEN 'per-occurrence' END AS scheduled_delivery,
    d.scheduled_delivery_code,
    CASE d.default_input_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', d.default_input_format_id)
    END AS default_input_format,
    -- Read as UTF-8, the way JobsView reads a job's input.
    CASE
        WHEN
            d.default_input_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, d.default_input)
    END AS default_input_text,
    d.alert_channel_name,
    d.alert_channel_name_override,
    d.alert_channel_name_effective,
    d.runbook_url,
    d.runbook_url_override,
    d.runbook_url_effective,
    d.display_name,
    d.display_name_override,
    d.display_name_effective,
    d.description,
    d.description_override,
    d.description_effective,
    d.created_at_utc,
    d.modified_at_utc,
    d.version
FROM {{schema}}.definitions AS d
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = d.namespace_id
GO

CREATE OR ALTER VIEW {{schema}}.deployments_view AS
SELECT
    ns.namespace_name,
    d.deployment_version,
    d.created_at_utc
FROM {{schema}}.deployments AS d
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = d.namespace_id
GO

CREATE OR ALTER VIEW {{schema}}.events_view AS
SELECT
    e.event_id,
    e.created_at_utc,
    ns.namespace_name,
    e.namespace_id,
    CASE e.entity_code WHEN 0 THEN 'unspecified' WHEN 1 THEN 'alert' WHEN 2 THEN 'calendar' WHEN 3 THEN 'definition' WHEN 4 THEN 'job' WHEN 5 THEN 'namespace' WHEN 6 THEN 'tenant' WHEN 7 THEN 'worker' END AS entity,
    e.entity_code,
    e.entity_id,
    CASE e.event_code WHEN 0 THEN 'unspecified' WHEN 1 THEN 'alert.acknowledged' WHEN 2 THEN 'alert.resolved' WHEN 3 THEN 'calendar.archived' WHEN 4 THEN 'calendar.draft-saved' WHEN 5 THEN 'calendar.published' WHEN 6 THEN 'definition.overrides-updated' WHEN 7 THEN 'definition.retired' WHEN 8 THEN 'job.cancelled' WHEN 9 THEN 'job.execution-failed' WHEN 10 THEN 'job.execution-orphaned' WHEN 11 THEN 'job.execution-succeeded' WHEN 12 THEN 'job.execution-yielded' WHEN 13 THEN 'job.failed' WHEN 14 THEN 'job.input-updated' WHEN 15 THEN 'job.note-recorded' WHEN 16 THEN 'job.paused' WHEN 17 THEN 'job.reprioritized' WHEN 18 THEN 'job.rescheduled' WHEN 19 THEN 'job.restarted' WHEN 20 THEN 'job.resumed' WHEN 21 THEN 'job.signal-cleared' WHEN 22 THEN 'job.signal-raised' WHEN 23 THEN 'job.slept' WHEN 24 THEN 'job.state-reset' WHEN 25 THEN 'job.suspended' WHEN 26 THEN 'job.wait-expired' WHEN 27 THEN 'namespace.deployed' WHEN 28 THEN 'namespace.resumed' WHEN 29 THEN 'namespace.suspended' WHEN 30 THEN 'namespace.updated' WHEN 31 THEN 'outbox.discarded' WHEN 32 THEN 'outbox.requeued' WHEN 33 THEN 'schedule.admitted' WHEN 34 THEN 'schedule.evaluation-failed' WHEN 35 THEN 'schedule.orphaned' WHEN 36 THEN 'schedule.pause-expired' WHEN 37 THEN 'schedule.paused' WHEN 38 THEN 'schedule.removed' WHEN 39 THEN 'schedule.resumed' WHEN 40 THEN 'schedule.retimed' WHEN 41 THEN 'schedule.skipped' WHEN 42 THEN 'schedule.triggered' WHEN 43 THEN 'schedule.upserted' WHEN 44 THEN 'tenant.resumed' WHEN 45 THEN 'tenant.suspended' WHEN 46 THEN 'tenant.updated' WHEN 47 THEN 'worker.died' WHEN 48 THEN 'worker.started' WHEN 49 THEN 'worker.stopped' END AS event,
    e.event_code,
    e.definition_id,
    d.definition_name,
    e.tenant_id,
    t.tenant_name,
    e.lineage_root_job_id,
    root.job_ref AS lineage_root_job_ref,
    e.worker_id,
    wkr.worker_ref,
    e.execution_number,
    e.duration_ms,
    e.wait_ms,
    e.event_message,
    e.actor,
    CASE e.details_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', e.details_format_id)
    END AS details_format,
    CASE
        WHEN
            e.details_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, e.details)
    END AS details_text
FROM {{schema}}.events AS e
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = e.namespace_id
LEFT JOIN {{schema}}.definitions AS d ON d.definition_id = e.definition_id
LEFT JOIN {{schema}}.tenants AS t
    ON t.tenant_id = COALESCE(e.tenant_id, CASE WHEN e.entity_code = 6 /* EntityKind.Tenant */ THEN e.entity_id END)
LEFT JOIN {{schema}}.jobs AS root ON root.job_id = e.lineage_root_job_id
LEFT JOIN {{schema}}.workers AS wkr ON wkr.worker_id = e.worker_id
GO

CREATE OR ALTER VIEW {{schema}}.jobs_view AS
SELECT
    j.job_id,
    j.job_ref,
    ns.namespace_name,
    d.definition_name,
    CASE j.job_kind_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'ordinary' WHEN 20 THEN 'permanent' WHEN 30 THEN 'occurrence' END AS job_kind,
    j.job_kind_code,
    CASE r.job_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'ready' WHEN 15 THEN 'blocked' WHEN 20 THEN 'suspended' WHEN 30 THEN 'paused' WHEN 40 THEN 'idle' WHEN 50 THEN 'executing' WHEN 100 THEN 'succeeded' WHEN 200 THEN 'failed' WHEN 220 THEN 'cancelled' END AS job_status,
    r.job_status_code,
    j.idempotency_key,
    j.correlation_key,
    j.concurrency_key,
    lane.lane_name,
    r.lane_position,
    j.parent_job_id,
    COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
    root.job_ref AS lineage_root_job_ref,
    j.tenant_id,
    t.tenant_name,
    j.schedule_id,
    CASE r.job_priority_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'bulk' WHEN 50 THEN 'normal' WHEN 70 THEN 'high' WHEN 90 THEN 'critical' WHEN 100 THEN 'realtime' END AS job_priority,
    r.job_priority_code,
    CASE j.input_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', j.input_format_id)
    END AS input_format,
    -- The bytes are read as UTF-8: they take the type and collation of the typed NULL, where a CAST reads them in the
    -- database's code page before any collation applies.
    CASE
        WHEN
            j.input_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, j.input)
    END AS input_text,
    CASE j.event_recording_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'failures' WHEN 20 THEN 'audit' END AS event_recording,
    j.event_recording_code,
    CASE r.result_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', r.result_format_id)
    END AS result_format,
    CASE
        WHEN
            r.result_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, r.result)
    END AS result_text,
    r.next_run_at_utc,
    r.execution_number,
    r.failure_count,
    r.leased_by_worker_id,
    w.host_name AS leased_by_worker_host_name,
    r.lease_expires_at_utc,
    r.retention_until_utc,
    j.created_at_utc,
    r.modified_at_utc,
    r.version
FROM {{schema}}.jobs AS j
JOIN {{schema}}.jobs_state AS r ON r.job_id = j.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
LEFT JOIN {{schema}}.jobs AS root ON root.job_id = COALESCE(j.lineage_root_job_id, j.job_id)
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = j.tenant_id
LEFT JOIN {{schema}}.workers AS w ON w.worker_id = r.leased_by_worker_id
LEFT JOIN {{schema}}.lanes AS lane WITH (FORCESEEK, NOLOCK) ON lane.lane_id = r.lane_id
GO

CREATE OR ALTER VIEW {{schema}}.schedules_view AS
SELECT
    s.schedule_id,
    ns.namespace_name,
    s.job_id,
    j.job_ref,
    s.definition_id,
    d.definition_name,
    s.schedule_name,
    CASE s.schedule_origin_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'declared' WHEN 20 THEN 'dynamic' END AS schedule_origin,
    s.schedule_origin_code,
    s.expression,
    s.time_zone_id,
    CASE s.expression_kind_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'cron' WHEN 20 THEN 'interval' WHEN 30 THEN 'calendar' END AS expression_kind,
    s.expression_kind_code,
    CASE s.misfire_strategy_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'skip' WHEN 20 THEN 'catch-up-once' WHEN 30 THEN 'catch-up-latest' WHEN 40 THEN 'catch-up-all' END AS misfire_strategy,
    s.misfire_strategy_code,
    s.interval_anchor_at_utc,
    CASE d.scheduled_delivery_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'permanent' WHEN 20 THEN 'per-occurrence' END AS scheduled_delivery,
    d.scheduled_delivery_code,
    s.max_outstanding,
    CASE s.full_behavior_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'wait' WHEN 20 THEN 'skip' END AS full_behavior,
    s.full_behavior_code,
    s.expire_after_seconds,
    CASE s.expire_action_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'continue' WHEN 20 THEN 'pause' END AS expire_action,
    s.expire_action_code,
    s.availability_calendar_name,
    s.start_at_utc,
    s.end_before_utc,
    t.tenant_name,
    CASE
        WHEN s.input_format_id IS NULL THEN NULL
        WHEN s.input_format_id = 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN s.input_format_id = 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', s.input_format_id)
    END AS input_format,
    CASE
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, s.input)
    END AS input_text,
    CASE s.schedule_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'active' WHEN 30 THEN 'paused' WHEN 240 THEN 'orphaned' END AS schedule_status,
    s.schedule_status_code,
    s.paused_until_utc,
    st.next_occurrence_at_utc,
    st.next_evaluation_at_utc,
    CASE st.evaluation_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'scheduled' WHEN 20 THEN 'waiting-for-capacity' WHEN 30 THEN 'exhausted' WHEN 40 THEN 'failing' WHEN 50 THEN 'job-unavailable' WHEN 60 THEN 'resumed' END AS evaluation_status,
    st.evaluation_status_code,
    st.outstanding_count,
    s.description,
    s.pause_message,
    s.created_at_utc,
    s.modified_at_utc,
    s.version
FROM {{schema}}.schedules AS s
JOIN {{schema}}.schedules_state AS st ON st.schedule_id = s.schedule_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = s.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = s.definition_id
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = s.tenant_id
GO

CREATE OR ALTER VIEW {{schema}}.steps_view AS
SELECT
    s.job_id,
    j.job_ref,
    ns.namespace_name,
    d.definition_name,
    s.step_name,
    CASE s.step_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'pending' WHEN 100 THEN 'succeeded' WHEN 200 THEN 'failed' WHEN 230 THEN 'interrupted' END AS step_status,
    s.step_status_code,
    s.failure_message,
    CASE s.result_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', s.result_format_id)
    END AS result_format,
    CASE
        WHEN
            s.result_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, s.result)
    END AS result_text,
    s.started_execution_number,
    s.recorded_execution_number,
    s.created_at_utc,
    s.modified_at_utc,
    s.version
FROM {{schema}}.steps AS s
JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
GO

CREATE OR ALTER VIEW {{schema}}.tags_view AS
SELECT
    CASE t.entity_code WHEN 0 THEN 'unspecified' WHEN 1 THEN 'alert' WHEN 2 THEN 'calendar' WHEN 3 THEN 'definition' WHEN 4 THEN 'job' WHEN 5 THEN 'namespace' WHEN 6 THEN 'tenant' WHEN 7 THEN 'worker' END AS entity,
    t.entity_code,
    t.entity_id,
    t.tag_name,
    t.tag_value,
    t.tag_value_search
FROM {{schema}}.tags AS t
GO

CREATE OR ALTER VIEW {{schema}}.workers_view AS
SELECT
    w.worker_id,
    w.worker_ref,
    ns.namespace_name,
    CASE w.worker_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'active' WHEN 80 THEN 'draining' WHEN 100 THEN 'stopped' WHEN 200 THEN 'dead' END AS worker_status,
    w.worker_status_code,
    w.deployment_version,
    w.host_name,
    w.engine_version,
    w.dotnet_version,
    w.process_id,
    w.max_concurrent_executors,
    w.last_seen_at_utc,
    w.expires_at_utc,
    w.created_at_utc,
    w.modified_at_utc,
    w.version
FROM {{schema}}.workers AS w
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = w.namespace_id
GO


IF NOT EXISTS (SELECT 1 FROM {{schema}}.migrations WHERE name = 'M20261220125055_init')
INSERT INTO {{schema}}.migrations (name, content_hash)
VALUES ('M20261220125055_init', {{content_hash}});
GO
