-- SQLite has no schemas; every name in main takes the prefix {{schema}}_.

-- checkpoints
CREATE TABLE IF NOT EXISTS {{schema}}.checkpoints (
    job_id integer NOT NULL,
    checkpoint_kind_code integer NOT NULL,
    checkpoint_name text NOT NULL,
    checkpoint_status_code integer NULL,
    due_at_utc integer NULL,
    value_format_id integer DEFAULT 0 NOT NULL,
    value blob NULL,
    execution_number integer NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT pk_checkpoints PRIMARY KEY (job_id, checkpoint_kind_code, checkpoint_name)
    , CONSTRAINT ck_checkpoints_value_pair CHECK ((value_format_id = 0 AND value IS NULL) OR (value_format_id <> 0 AND value IS NOT NULL))
    , CONSTRAINT ck_checkpoints_kind_shape CHECK ((checkpoint_kind_code NOT IN (10, 40, 70) OR (checkpoint_status_code IS NULL AND due_at_utc IS NULL)) AND (checkpoint_kind_code NOT IN (20, 30, 50, 60) OR checkpoint_status_code IS NOT NULL) AND (checkpoint_kind_code <> 30 OR due_at_utc IS NOT NULL))
    , CONSTRAINT ck_checkpoints_checkpoint_kind_code_byte CHECK (checkpoint_kind_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_checkpoints_checkpoint_status_code_byte CHECK (checkpoint_status_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_checkpoints_value_format_id_byte CHECK (value_format_id BETWEEN 0 AND 255)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_checkpoints_pending_latches ON {{schema}}_checkpoints (job_id, checkpoint_name) WHERE checkpoint_kind_code = 50 AND checkpoint_status_code = 10;

-- definitions
CREATE TABLE IF NOT EXISTS {{schema}}.definitions (
    definition_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_id integer NOT NULL,
    definition_name text NOT NULL,
    definition_status_code integer NOT NULL,
    definition_hash text NOT NULL,
    created_deployment_version text NOT NULL,
    input_type_name text NOT NULL,
    input_format_id integer NOT NULL,
    input_format_name text NOT NULL,
    result_type_name text NULL,
    result_format_id integer NOT NULL,
    result_format_name text NOT NULL,
    tenant_requirement_code integer NOT NULL,
    manifest text NOT NULL,
    input_template_json text NULL,
    job_priority_code integer NOT NULL,
    job_priority_code_override integer NULL,
    job_priority_code_effective integer AS (COALESCE(job_priority_code_override, job_priority_code)) VIRTUAL,
    max_attempts integer NOT NULL,
    max_attempts_override integer NULL,
    max_attempts_effective integer AS (COALESCE(max_attempts_override, max_attempts)) VIRTUAL,
    concurrency_limit integer NULL,
    concurrency_limit_override integer NULL,
    concurrency_limit_effective integer AS (COALESCE(concurrency_limit_override, concurrency_limit)) VIRTUAL,
    rate_limit text NULL,
    rate_limit_override text NULL,
    rate_limit_effective text AS (COALESCE(rate_limit_override, rate_limit)) VIRTUAL,
    rate_name text NULL,
    lane_name text NULL,
    backoff text NOT NULL,
    backoff_override text NULL,
    backoff_effective text AS (COALESCE(backoff_override, backoff)) VIRTUAL,
    execution_timeout_seconds integer NOT NULL,
    execution_timeout_seconds_override integer NULL,
    execution_timeout_seconds_effective integer AS (COALESCE(execution_timeout_seconds_override, execution_timeout_seconds)) VIRTUAL,
    deadline_seconds integer NOT NULL,
    deadline_seconds_override integer NULL,
    deadline_seconds_effective integer AS (COALESCE(deadline_seconds_override, deadline_seconds)) VIRTUAL,
    deadline_behavior_code integer NOT NULL,
    deadline_behavior_code_override integer NULL,
    deadline_behavior_code_effective integer AS (COALESCE(deadline_behavior_code_override, deadline_behavior_code)) VIRTUAL,
    retention_seconds integer NOT NULL,
    retention_seconds_override integer NULL,
    retention_seconds_effective integer AS (COALESCE(retention_seconds_override, retention_seconds)) VIRTUAL,
    event_recording_code integer NOT NULL,
    event_recording_code_override integer NULL,
    event_recording_code_effective integer AS (COALESCE(event_recording_code_override, event_recording_code)) VIRTUAL,
    alert_profile_code integer NOT NULL,
    alert_profile_code_override integer NULL,
    alert_profile_code_effective integer AS (COALESCE(alert_profile_code_override, alert_profile_code)) VIRTUAL,
    firing_failure_policy_code integer NOT NULL,
    scheduled_delivery_code integer NOT NULL,
    default_input_format_id integer DEFAULT 0 NOT NULL,
    default_input blob NULL,
    alert_channel_name text NULL,
    alert_channel_name_override text NULL,
    alert_channel_name_effective text AS (COALESCE(alert_channel_name_override, alert_channel_name)) VIRTUAL,
    runbook_url text NULL,
    runbook_url_override text NULL,
    runbook_url_effective text AS (COALESCE(runbook_url_override, runbook_url)) VIRTUAL,
    display_name text NULL,
    display_name_override text NULL,
    display_name_effective text AS (COALESCE(display_name_override, display_name)) VIRTUAL,
    description text NULL,
    description_override text NULL,
    description_effective text AS (COALESCE(description_override, description)) VIRTUAL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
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
    , CONSTRAINT ck_definitions_definition_status_code_byte CHECK (definition_status_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_input_format_id_byte CHECK (input_format_id BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_result_format_id_byte CHECK (result_format_id BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_tenant_requirement_code_byte CHECK (tenant_requirement_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_job_priority_code_byte CHECK (job_priority_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_job_priority_code_override_byte CHECK (job_priority_code_override BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_job_priority_code_effective_byte CHECK (job_priority_code_effective BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_deadline_behavior_code_byte CHECK (deadline_behavior_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_deadline_behavior_code_override_byte CHECK (deadline_behavior_code_override BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_deadline_behavior_code_effective_byte CHECK (deadline_behavior_code_effective BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_event_recording_code_byte CHECK (event_recording_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_event_recording_code_override_byte CHECK (event_recording_code_override BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_event_recording_code_effective_byte CHECK (event_recording_code_effective BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_alert_profile_code_byte CHECK (alert_profile_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_alert_profile_code_override_byte CHECK (alert_profile_code_override BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_alert_profile_code_effective_byte CHECK (alert_profile_code_effective BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_firing_failure_policy_code_byte CHECK (firing_failure_policy_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_scheduled_delivery_code_byte CHECK (scheduled_delivery_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_definitions_default_input_format_id_byte CHECK (default_input_format_id BETWEEN 0 AND 255)
) STRICT;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_definitions_namespace_name ON {{schema}}_definitions (namespace_id, definition_name);

-- deployments
CREATE TABLE IF NOT EXISTS {{schema}}.deployments (
    namespace_id integer NOT NULL,
    deployment_version text NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL
    , CONSTRAINT pk_deployments PRIMARY KEY (namespace_id, deployment_version)
) WITHOUT ROWID, STRICT;

-- events
CREATE TABLE IF NOT EXISTS {{schema}}.events (
    event_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_id integer NOT NULL,
    worker_id integer DEFAULT 0 NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    entity_code integer NOT NULL,
    entity_id integer NOT NULL,
    event_code integer NOT NULL,
    definition_id integer NULL,
    tenant_id integer NULL,
    lineage_root_job_id integer NULL,
    execution_number integer NULL,
    duration_ms integer NULL,
    wait_ms integer NULL,
    event_message text NULL,
    actor text NULL,
    details_format_id integer DEFAULT 0 NOT NULL,
    details blob NULL
    , CONSTRAINT ck_events_details_pair CHECK ((details_format_id = 0 AND details IS NULL) OR (details_format_id <> 0 AND details IS NOT NULL))
    , CONSTRAINT ck_events_job_lineage CHECK (entity_code <> 4 OR lineage_root_job_id IS NOT NULL)
    , CONSTRAINT ck_events_attempt_execution CHECK (entity_code <> 4 OR event_code NOT IN (9, 10, 11, 13) OR execution_number IS NOT NULL)
    , CONSTRAINT ck_events_entity_code_byte CHECK (entity_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_events_event_code_byte CHECK (event_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_events_details_format_id_byte CHECK (details_format_id BETWEEN 0 AND 255)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_events_alertable ON {{schema}}_events (namespace_id, created_at_utc, execution_number, event_id) WHERE entity_code = 4 AND (event_code IN (9, 10, 13) OR (event_code = 11 AND execution_number > 1));
CREATE INDEX IF NOT EXISTS {{schema}}.ix_events_namespace_timeline ON {{schema}}_events (namespace_id, event_code, created_at_utc, event_id);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_events_entity_timeline ON {{schema}}_events (entity_code, entity_id, created_at_utc, event_id);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_events_namespace_created ON {{schema}}_events (namespace_id, created_at_utc, event_id);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_events_duration ON {{schema}}_events (namespace_id, definition_id, created_at_utc) WHERE event_code IN (9, 11, 13) AND duration_ms IS NOT NULL;

-- jobs
CREATE TABLE IF NOT EXISTS {{schema}}.jobs (
    job_id integer PRIMARY KEY AUTOINCREMENT,
    job_ref text NOT NULL,
    job_kind_code integer NOT NULL,
    namespace_id integer NOT NULL,
    definition_id integer NOT NULL,
    lineage_root_job_id integer NULL,
    parent_job_id integer NULL,
    tenant_id integer NULL,
    schedule_id integer NULL,
    idempotency_key text NULL,
    correlation_key text NULL,
    concurrency_key text NULL,
    input_format_id integer NOT NULL,
    input blob NULL,
    event_recording_code integer NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL
    , CONSTRAINT ck_jobs_input_pair CHECK ((input_format_id = 0 AND input IS NULL) OR (input_format_id <> 0 AND input IS NOT NULL))
    , CONSTRAINT ck_jobs_lineage_pair CHECK ((parent_job_id IS NULL AND lineage_root_job_id IS NULL) OR (parent_job_id IS NOT NULL AND lineage_root_job_id IS NOT NULL))
    , CONSTRAINT ck_jobs_occurrence_schedule CHECK ((job_kind_code = 30 AND schedule_id IS NOT NULL) OR (job_kind_code <> 30 AND schedule_id IS NULL))
    , CONSTRAINT ck_jobs_job_kind_code_byte CHECK (job_kind_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_jobs_input_format_id_byte CHECK (input_format_id BETWEEN 0 AND 255)
    , CONSTRAINT ck_jobs_event_recording_code_byte CHECK (event_recording_code BETWEEN 0 AND 255)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_parent ON {{schema}}_jobs (parent_job_id) WHERE parent_job_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_namespace_created ON {{schema}}_jobs (namespace_id, created_at_utc, job_id);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_correlation_key ON {{schema}}_jobs (correlation_key, created_at_utc, job_id) WHERE correlation_key IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_jobs_ref ON {{schema}}_jobs (job_ref);
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_jobs_idempotency_key_root ON {{schema}}_jobs (namespace_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NULL;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_jobs_idempotency_key_child ON {{schema}}_jobs (parent_job_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_jobs_slot ON {{schema}}_jobs (definition_id) WHERE job_kind_code = 20;

-- alerts
CREATE TABLE IF NOT EXISTS {{schema}}.alerts (
    alert_id integer PRIMARY KEY AUTOINCREMENT,
    alert_ref text NOT NULL,
    namespace_id integer NOT NULL,
    job_id integer NULL,
    job_ref text NULL,
    alert_severity_code integer NOT NULL,
    alert_kind_code integer NOT NULL,
    title text NOT NULL,
    alert_message text NOT NULL,
    channel_name text NOT NULL,
    deduplication_key text NULL,
    occurrence_count integer NOT NULL,
    last_projected_execution_number integer NULL,
    resolved_at_utc integer NULL,
    acknowledged_at_utc integer NULL,
    delivery_status_code integer NOT NULL,
    retry_count integer NOT NULL,
    retry_after_utc integer NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT ck_alerts_job_ref_pair CHECK ((job_id IS NULL AND job_ref IS NULL) OR (job_id IS NOT NULL AND job_ref IS NOT NULL))
    , CONSTRAINT ck_alerts_occurrence_count CHECK (occurrence_count >= 1)
    , CONSTRAINT ck_alerts_alert_severity_code_byte CHECK (alert_severity_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_alerts_alert_kind_code_byte CHECK (alert_kind_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_alerts_delivery_status_code_byte CHECK (delivery_status_code BETWEEN 0 AND 255)
    , CONSTRAINT fk_alerts_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}_jobs (job_id)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_alerts_deduplication_key_identity ON {{schema}}_alerts (namespace_id, deduplication_key) WHERE deduplication_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_alerts_delivery_due ON {{schema}}_alerts (namespace_id, delivery_status_code, retry_after_utc, alert_id);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_alerts_namespace_created ON {{schema}}_alerts (namespace_id, created_at_utc DESC, alert_id DESC);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_alerts_namespace_unresolved ON {{schema}}_alerts (namespace_id, created_at_utc DESC, alert_id DESC) WHERE resolved_at_utc IS NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_alerts_job ON {{schema}}_alerts (job_id, alert_id) WHERE job_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_alerts_ref ON {{schema}}_alerts (alert_ref);
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_alerts_deduplication_key ON {{schema}}_alerts (namespace_id, deduplication_key) WHERE deduplication_key IS NOT NULL AND resolved_at_utc IS NULL;

-- lanes
CREATE TABLE IF NOT EXISTS {{schema}}.lanes (
    lane_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_id integer NOT NULL,
    lane_name text NOT NULL,
    last_position integer DEFAULT 0 NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL
    , CONSTRAINT ck_lanes_last_position CHECK (last_position >= 0)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_lanes_namespace ON {{schema}}_lanes (namespace_id, lane_id);
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_lanes_namespace_name ON {{schema}}_lanes (namespace_id, lane_name);

-- jobs_state
CREATE TABLE IF NOT EXISTS {{schema}}.jobs_state (
    job_id integer NOT NULL,
    namespace_id integer NOT NULL,
    lane_id integer NULL,
    lane_position integer NULL,
    job_status_code integer NOT NULL,
    job_priority_code integer NOT NULL,
    next_run_at_utc integer NULL,
    execution_number integer NOT NULL,
    failure_count integer NOT NULL,
    leased_by_worker_id integer NULL,
    lease_expires_at_utc integer NULL,
    retention_until_utc integer NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    result_format_id integer DEFAULT 0 NOT NULL,
    result blob NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT pk_jobs_state PRIMARY KEY (job_id)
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
    , CONSTRAINT ck_jobs_state_job_status_code_byte CHECK (job_status_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_jobs_state_job_priority_code_byte CHECK (job_priority_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_jobs_state_result_format_id_byte CHECK (result_format_id BETWEEN 0 AND 255)
    , CONSTRAINT fk_jobs_state_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}_jobs (job_id)
    , CONSTRAINT fk_jobs_state_lanes FOREIGN KEY (lane_id) REFERENCES {{schema}}_lanes (lane_id)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_state_claim_ready ON {{schema}}_jobs_state (namespace_id, job_priority_code DESC, next_run_at_utc, job_id, job_status_code) WHERE job_status_code IN (10, 20) AND next_run_at_utc IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_state_retention ON {{schema}}_jobs_state (namespace_id, retention_until_utc, job_id) WHERE retention_until_utc IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_state_worker_inflight ON {{schema}}_jobs_state (leased_by_worker_id, job_id) WHERE leased_by_worker_id IS NOT NULL AND job_status_code = 50;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_state_lane ON {{schema}}_jobs_state (lane_id, lane_position) WHERE lane_id IS NOT NULL AND job_status_code IN (10, 15, 20, 30, 50);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_jobs_state_failed ON {{schema}}_jobs_state (namespace_id, job_id) WHERE job_status_code = 200;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_jobs_state_lane_position ON {{schema}}_jobs_state (lane_id, lane_position) WHERE lane_id IS NOT NULL;

-- ledgers
CREATE TABLE IF NOT EXISTS {{schema}}.ledgers (
    ledger_id integer DEFAULT 1 NOT NULL,
    ledger_name text NULL,
    display_name text NULL,
    description text NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL
    , CONSTRAINT pk_ledgers PRIMARY KEY (ledger_id)
    , CONSTRAINT ck_ledgers_single CHECK (ledger_id = 1)
) STRICT;

-- locks
CREATE TABLE IF NOT EXISTS {{schema}}.locks (
    namespace_id integer NOT NULL,
    lock_kind_code integer NOT NULL,
    lock_key text NOT NULL,
    slot integer NOT NULL,
    job_id integer NOT NULL,
    expires_at_utc integer NOT NULL,
    hold_token text NOT NULL,
    next_start_at_utc integer NULL
    , CONSTRAINT pk_locks PRIMARY KEY (namespace_id, lock_kind_code, lock_key, slot)
    , CONSTRAINT ck_locks_slot CHECK (slot >= 0 AND (lock_kind_code NOT IN (10, 30) OR slot = 0))
    , CONSTRAINT ck_locks_next_start CHECK ((lock_kind_code <> 30 OR next_start_at_utc IS NOT NULL) AND (lock_kind_code NOT IN (10, 20, 40) OR next_start_at_utc IS NULL))
    , CONSTRAINT ck_locks_lock_kind_code_byte CHECK (lock_kind_code BETWEEN 0 AND 255)
) WITHOUT ROWID, STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_locks_reclaim_expired ON {{schema}}_locks (expires_at_utc);

-- namespaces
CREATE TABLE IF NOT EXISTS {{schema}}.namespaces (
    namespace_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_name text NOT NULL,
    owner_team text NULL,
    description text NULL,
    namespace_status_code integer NOT NULL,
    deployment_version text NULL,
    recovery_due_at_utc integer NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT ck_namespaces_namespace_status_code_byte CHECK (namespace_status_code BETWEEN 0 AND 255)
) STRICT;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_namespaces_name ON {{schema}}_namespaces (namespace_name);

-- Seed: reserved system namespace (namespace_id=1, 'sys') for cross-namespace audit events. Collation-neutral.
INSERT OR IGNORE INTO {{schema}}.namespaces (namespace_id, namespace_name, namespace_status_code, description, created_at_utc, modified_at_utc)
VALUES (1, 'sys', 10, 'Reserved system namespace for cross-namespace audit events.', CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER), CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER));

-- calendars
CREATE TABLE IF NOT EXISTS {{schema}}.calendars (
    calendar_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_id integer NOT NULL,
    calendar_name text NOT NULL,
    version integer NOT NULL,
    calendar_role_code integer NOT NULL,
    definition_format_id integer NOT NULL,
    definition blob NOT NULL,
    content_hash text NOT NULL,
    calendar_status_code integer NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    published_at_utc integer NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL
    , CONSTRAINT ck_calendars_version CHECK (version > 0)
    , CONSTRAINT ck_calendars_calendar_role_code_byte CHECK (calendar_role_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_calendars_definition_format_id_byte CHECK (definition_format_id BETWEEN 0 AND 255)
    , CONSTRAINT ck_calendars_calendar_status_code_byte CHECK (calendar_status_code BETWEEN 0 AND 255)
    , CONSTRAINT fk_calendars_namespaces FOREIGN KEY (namespace_id) REFERENCES {{schema}}_namespaces (namespace_id)
) STRICT;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_calendars_namespace_name_version ON {{schema}}_calendars (namespace_id, calendar_name, version);
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_calendars_current ON {{schema}}_calendars (namespace_id, calendar_name) WHERE calendar_status_code = 20;

-- sequences
CREATE TABLE IF NOT EXISTS {{schema}}.sequences (
    sequence_name text NOT NULL,
    last_value integer NOT NULL
    , CONSTRAINT pk_sequences PRIMARY KEY (sequence_name)
) STRICT;

-- steps
CREATE TABLE IF NOT EXISTS {{schema}}.steps (
    job_id integer NOT NULL,
    step_name text NOT NULL,
    step_status_code integer NOT NULL,
    failure_message text NULL,
    result_format_id integer NOT NULL,
    result blob NULL,
    started_execution_number integer NULL,
    recorded_execution_number integer NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT pk_steps PRIMARY KEY (job_id, step_name)
    , CONSTRAINT ck_steps_result_pair CHECK ((result_format_id = 0 AND result IS NULL) OR (result_format_id <> 0 AND result IS NOT NULL))
    , CONSTRAINT ck_steps_result_succeeded CHECK (result_format_id = 0 OR step_status_code = 100)
    , CONSTRAINT ck_steps_recorded_execution CHECK (step_status_code <> 10 OR recorded_execution_number IS NULL)
    , CONSTRAINT ck_steps_step_status_code_byte CHECK (step_status_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_steps_result_format_id_byte CHECK (result_format_id BETWEEN 0 AND 255)
) STRICT;

-- tags
CREATE TABLE IF NOT EXISTS {{schema}}.tags (
    entity_code integer NOT NULL,
    entity_id integer NOT NULL,
    tag_name text NOT NULL,
    tag_value text NULL,
    tag_value_search text NULL
    , CONSTRAINT pk_tags PRIMARY KEY (entity_code, entity_id, tag_name)
    , CONSTRAINT ck_tags_entity_id CHECK (entity_id > 0)
    , CONSTRAINT ck_tags_value_search CHECK ((tag_value IS NULL AND tag_value_search IS NULL) OR (tag_value IS NOT NULL AND tag_value_search IS NOT NULL))
    , CONSTRAINT ck_tags_entity_code_byte CHECK (entity_code BETWEEN 0 AND 255)
) WITHOUT ROWID, STRICT;

-- tenants
CREATE TABLE IF NOT EXISTS {{schema}}.tenants (
    tenant_id integer PRIMARY KEY AUTOINCREMENT,
    tenant_name text NOT NULL,
    tenant_status_code integer NOT NULL,
    display_name text NULL,
    description text NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT ck_tenants_tenant_status_code_byte CHECK (tenant_status_code BETWEEN 0 AND 255)
) STRICT;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_tenants_name ON {{schema}}_tenants (tenant_name);

-- schedules
CREATE TABLE IF NOT EXISTS {{schema}}.schedules (
    schedule_id integer PRIMARY KEY AUTOINCREMENT,
    namespace_id integer NOT NULL,
    job_id integer NULL,
    definition_id integer NOT NULL,
    schedule_name text NOT NULL,
    schedule_origin_code integer DEFAULT 10 NOT NULL,
    expression text NOT NULL,
    time_zone_id text NOT NULL,
    expression_kind_code integer NOT NULL,
    misfire_strategy_code integer NOT NULL,
    interval_anchor_at_utc integer NULL,
    timing_fingerprint text NOT NULL,
    max_outstanding integer NOT NULL,
    full_behavior_code integer NOT NULL,
    expire_after_seconds integer NULL,
    expire_action_code integer NULL,
    availability_calendar_name text NULL,
    start_at_utc integer NULL,
    end_before_utc integer NULL,
    tenant_id integer NULL,
    input_format_id integer NULL,
    input blob NULL,
    schedule_status_code integer NOT NULL,
    paused_until_utc integer NULL,
    description text NULL,
    pause_message text NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT ck_schedules_paused_pair CHECK (schedule_status_code = 30 OR paused_until_utc IS NULL)
    , CONSTRAINT ck_schedules_max_outstanding CHECK (max_outstanding >= 1)
    , CONSTRAINT ck_schedules_expire_pair CHECK ((expire_after_seconds IS NULL AND expire_action_code IS NULL) OR (expire_after_seconds IS NOT NULL AND expire_action_code IS NOT NULL))
    , CONSTRAINT ck_schedules_expire_after CHECK (expire_after_seconds IS NULL OR expire_after_seconds > 0)
    , CONSTRAINT ck_schedules_bounds CHECK (start_at_utc IS NULL OR end_before_utc IS NULL OR start_at_utc < end_before_utc)
    , CONSTRAINT ck_schedules_input_pair CHECK ((input_format_id IS NULL AND input IS NULL) OR (input_format_id = 0 AND input IS NULL) OR (input_format_id IS NOT NULL AND input_format_id <> 0 AND input IS NOT NULL))
    , CONSTRAINT ck_schedules_dynamic_payload CHECK (job_id IS NULL OR (tenant_id IS NULL AND input_format_id IS NULL))
    , CONSTRAINT ck_schedules_schedule_origin_code_byte CHECK (schedule_origin_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_expression_kind_code_byte CHECK (expression_kind_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_misfire_strategy_code_byte CHECK (misfire_strategy_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_full_behavior_code_byte CHECK (full_behavior_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_expire_action_code_byte CHECK (expire_action_code BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_input_format_id_byte CHECK (input_format_id BETWEEN 0 AND 255)
    , CONSTRAINT ck_schedules_schedule_status_code_byte CHECK (schedule_status_code BETWEEN 0 AND 255)
    , CONSTRAINT fk_schedules_jobs FOREIGN KEY (job_id) REFERENCES {{schema}}_jobs (job_id)
    , CONSTRAINT fk_schedules_definitions FOREIGN KEY (definition_id) REFERENCES {{schema}}_definitions (definition_id)
    , CONSTRAINT fk_schedules_tenants FOREIGN KEY (tenant_id) REFERENCES {{schema}}_tenants (tenant_id)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_schedules_job ON {{schema}}_schedules (job_id, schedule_id) WHERE job_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_schedules_tenant ON {{schema}}_schedules (tenant_id, namespace_id, schedule_id) WHERE tenant_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_schedules_definition_name ON {{schema}}_schedules (definition_id, schedule_name);

-- schedules_state
CREATE TABLE IF NOT EXISTS {{schema}}.schedules_state (
    schedule_id integer NOT NULL,
    namespace_id integer NOT NULL,
    next_occurrence_at_utc integer NULL,
    next_evaluation_at_utc integer NULL,
    evaluation_status_code integer NOT NULL,
    outstanding_count integer DEFAULT 0 NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT pk_schedules_state PRIMARY KEY (schedule_id)
    , CONSTRAINT ck_schedules_state_outstanding_count CHECK (outstanding_count >= 0)
    , CONSTRAINT ck_schedules_state_evaluation_status_code_byte CHECK (evaluation_status_code BETWEEN 0 AND 255)
    , CONSTRAINT fk_schedules_state_schedules FOREIGN KEY (schedule_id) REFERENCES {{schema}}_schedules (schedule_id)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_schedules_state_namespace_next ON {{schema}}_schedules_state (namespace_id, next_occurrence_at_utc, schedule_id) WHERE next_occurrence_at_utc IS NOT NULL;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_schedules_state_due ON {{schema}}_schedules_state (namespace_id, next_evaluation_at_utc, schedule_id) WHERE next_evaluation_at_utc IS NOT NULL;

-- workers
CREATE TABLE IF NOT EXISTS {{schema}}.workers (
    worker_id integer PRIMARY KEY AUTOINCREMENT,
    worker_ref text NOT NULL,
    namespace_id integer NOT NULL,
    worker_status_code integer NOT NULL,
    deployment_version text NOT NULL,
    host_name text NOT NULL,
    engine_version text NULL,
    dotnet_version text NULL,
    process_id integer NULL,
    max_concurrent_executors integer NOT NULL,
    last_seen_at_utc integer NOT NULL,
    expires_at_utc integer NOT NULL,
    created_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    modified_at_utc integer DEFAULT (CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)) NOT NULL,
    version integer DEFAULT 0 NOT NULL
    , CONSTRAINT ck_workers_max_concurrent_executors CHECK (max_concurrent_executors > 0)
    , CONSTRAINT ck_workers_worker_status_code_byte CHECK (worker_status_code BETWEEN 0 AND 255)
    , CONSTRAINT fk_workers_namespaces FOREIGN KEY (namespace_id) REFERENCES {{schema}}_namespaces (namespace_id)
) STRICT;
CREATE INDEX IF NOT EXISTS {{schema}}.ix_workers_namespace_status_last_seen ON {{schema}}_workers (namespace_id, worker_status_code, last_seen_at_utc);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_workers_status_last_seen ON {{schema}}_workers (worker_status_code, last_seen_at_utc);
CREATE INDEX IF NOT EXISTS {{schema}}.ix_workers_namespace_last_seen ON {{schema}}_workers (namespace_id, last_seen_at_utc DESC, worker_id DESC);
CREATE UNIQUE INDEX IF NOT EXISTS {{schema}}.ux_workers_ref ON {{schema}}_workers (worker_ref);

DROP VIEW IF EXISTS {{schema}}.alerts_view;
CREATE VIEW {{schema}}.alerts_view AS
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
    strftime('%Y-%m-%dT%H:%M:%fZ', a.resolved_at_utc / 1000.0, 'unixepoch') AS resolved_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', a.acknowledged_at_utc / 1000.0, 'unixepoch') AS acknowledged_at_utc,
    CASE a.delivery_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'pending' WHEN 20 THEN 'retrying' WHEN 100 THEN 'delivered' WHEN 150 THEN 'suppressed' WHEN 200 THEN 'failed' END AS delivery_status,
    a.delivery_status_code,
    a.retry_count,
    strftime('%Y-%m-%dT%H:%M:%fZ', a.retry_after_utc / 1000.0, 'unixepoch') AS retry_after_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', a.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', a.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    a.version
FROM {{schema}}.alerts AS a
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = a.namespace_id
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = a.job_id
LEFT JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id;

DROP VIEW IF EXISTS {{schema}}.calendars_view;
CREATE VIEW {{schema}}.calendars_view AS
SELECT
    c.calendar_id,
    ns.namespace_name,
    c.calendar_name,
    c.version,
    CASE c.calendar_role_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'occurrence' WHEN 20 THEN 'availability' END AS calendar_role,
    c.calendar_role_code,
    CASE WHEN c.definition_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(c.definition AS TEXT) END AS definition_text,
    c.content_hash,
    CASE c.calendar_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'draft' WHEN 20 THEN 'published' WHEN 150 THEN 'superseded' WHEN 240 THEN 'archived' END AS calendar_status,
    c.calendar_status_code,
    strftime('%Y-%m-%dT%H:%M:%fZ', c.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', c.published_at_utc / 1000.0, 'unixepoch') AS published_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', c.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc
FROM {{schema}}.calendars AS c
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = c.namespace_id;

DROP VIEW IF EXISTS {{schema}}.checkpoints_view;
CREATE VIEW {{schema}}.checkpoints_view AS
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
    strftime('%Y-%m-%dT%H:%M:%fZ', c.due_at_utc / 1000.0, 'unixepoch') AS due_at_utc,
    CASE c.value_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE 'custom-' || CAST(c.value_format_id AS TEXT)
    END AS value_format,
    CASE WHEN c.value_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(c.value AS TEXT) END AS value_text,
    c.execution_number,
    strftime('%Y-%m-%dT%H:%M:%fZ', c.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', c.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    c.version
FROM {{schema}}.checkpoints AS c
JOIN {{schema}}.jobs AS j ON j.job_id = c.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id;

DROP VIEW IF EXISTS {{schema}}.definitions_view;
CREATE VIEW {{schema}}.definitions_view AS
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
        ELSE 'custom-' || CAST(d.default_input_format_id AS TEXT)
    END AS default_input_format,
    CASE WHEN d.default_input_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(d.default_input AS TEXT) END AS default_input_text,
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
    strftime('%Y-%m-%dT%H:%M:%fZ', d.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', d.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    d.version
FROM {{schema}}.definitions AS d
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = d.namespace_id;

DROP VIEW IF EXISTS {{schema}}.deployments_view;
CREATE VIEW {{schema}}.deployments_view AS
SELECT
    ns.namespace_name,
    d.deployment_version,
    strftime('%Y-%m-%dT%H:%M:%fZ', d.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc
FROM {{schema}}.deployments AS d
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = d.namespace_id;

DROP VIEW IF EXISTS {{schema}}.events_view;
CREATE VIEW {{schema}}.events_view AS
SELECT
    e.event_id,
    strftime('%Y-%m-%dT%H:%M:%fZ', e.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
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
        ELSE 'custom-' || CAST(e.details_format_id AS TEXT)
    END AS details_format,
    CASE WHEN e.details_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(e.details AS TEXT) END AS details_text
FROM {{schema}}.events AS e
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = e.namespace_id
LEFT JOIN {{schema}}.definitions AS d ON d.definition_id = e.definition_id
LEFT JOIN {{schema}}.tenants AS t
    ON t.tenant_id = COALESCE(e.tenant_id, CASE WHEN e.entity_code = 6 /* EntityKind.Tenant */ THEN e.entity_id END)
LEFT JOIN {{schema}}.jobs AS root ON root.job_id = e.lineage_root_job_id
LEFT JOIN {{schema}}.workers AS wkr ON wkr.worker_id = e.worker_id;

DROP VIEW IF EXISTS {{schema}}.jobs_view;
CREATE VIEW {{schema}}.jobs_view AS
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
        ELSE 'custom-' || CAST(j.input_format_id AS TEXT)
    END AS input_format,
    CASE WHEN j.input_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(j.input AS TEXT) END AS input_text,
    CASE j.event_recording_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'failures' WHEN 20 THEN 'audit' END AS event_recording,
    j.event_recording_code,
    CASE r.result_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE 'custom-' || CAST(r.result_format_id AS TEXT)
    END AS result_format,
    CASE WHEN r.result_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(r.result AS TEXT) END AS result_text,
    strftime('%Y-%m-%dT%H:%M:%fZ', r.next_run_at_utc / 1000.0, 'unixepoch') AS next_run_at_utc,
    r.execution_number,
    r.failure_count,
    r.leased_by_worker_id,
    w.host_name AS leased_by_worker_host_name,
    strftime('%Y-%m-%dT%H:%M:%fZ', r.lease_expires_at_utc / 1000.0, 'unixepoch') AS lease_expires_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', r.retention_until_utc / 1000.0, 'unixepoch') AS retention_until_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', j.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', r.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    r.version
FROM {{schema}}.jobs AS j
JOIN {{schema}}.jobs_state AS r ON r.job_id = j.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
LEFT JOIN {{schema}}.jobs AS root ON root.job_id = COALESCE(j.lineage_root_job_id, j.job_id)
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = j.tenant_id
LEFT JOIN {{schema}}.workers AS w ON w.worker_id = r.leased_by_worker_id
LEFT JOIN {{schema}}.lanes AS lane ON lane.lane_id = r.lane_id;

DROP VIEW IF EXISTS {{schema}}.schedules_view;
CREATE VIEW {{schema}}.schedules_view AS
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
    strftime('%Y-%m-%dT%H:%M:%fZ', s.interval_anchor_at_utc / 1000.0, 'unixepoch') AS interval_anchor_at_utc,
    CASE d.scheduled_delivery_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'permanent' WHEN 20 THEN 'per-occurrence' END AS scheduled_delivery,
    d.scheduled_delivery_code,
    s.max_outstanding,
    CASE s.full_behavior_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'wait' WHEN 20 THEN 'skip' END AS full_behavior,
    s.full_behavior_code,
    s.expire_after_seconds,
    CASE s.expire_action_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'continue' WHEN 20 THEN 'pause' END AS expire_action,
    s.expire_action_code,
    s.availability_calendar_name,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.start_at_utc / 1000.0, 'unixepoch') AS start_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.end_before_utc / 1000.0, 'unixepoch') AS end_before_utc,
    t.tenant_name,
    CASE
        WHEN s.input_format_id IS NULL THEN NULL
        WHEN s.input_format_id = 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN s.input_format_id = 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE 'custom-' || CAST(s.input_format_id AS TEXT)
    END AS input_format,
    CASE WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(s.input AS TEXT) END AS input_text,
    CASE s.schedule_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'active' WHEN 30 THEN 'paused' WHEN 240 THEN 'orphaned' END AS schedule_status,
    s.schedule_status_code,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.paused_until_utc / 1000.0, 'unixepoch') AS paused_until_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', st.next_occurrence_at_utc / 1000.0, 'unixepoch') AS next_occurrence_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', st.next_evaluation_at_utc / 1000.0, 'unixepoch') AS next_evaluation_at_utc,
    CASE st.evaluation_status_code WHEN 0 THEN 'unspecified' WHEN 10 THEN 'scheduled' WHEN 20 THEN 'waiting-for-capacity' WHEN 30 THEN 'exhausted' WHEN 40 THEN 'failing' WHEN 50 THEN 'job-unavailable' WHEN 60 THEN 'resumed' END AS evaluation_status,
    st.evaluation_status_code,
    st.outstanding_count,
    s.description,
    s.pause_message,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    s.version
FROM {{schema}}.schedules AS s
JOIN {{schema}}.schedules_state AS st ON st.schedule_id = s.schedule_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = s.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = s.definition_id
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = s.tenant_id;

DROP VIEW IF EXISTS {{schema}}.steps_view;
CREATE VIEW {{schema}}.steps_view AS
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
        ELSE 'custom-' || CAST(s.result_format_id AS TEXT)
    END AS result_format,
    CASE WHEN s.result_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(s.result AS TEXT) END AS result_text,
    s.started_execution_number,
    s.recorded_execution_number,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    s.version
FROM {{schema}}.steps AS s
JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id;

DROP VIEW IF EXISTS {{schema}}.tags_view;
CREATE VIEW {{schema}}.tags_view AS
SELECT
    CASE t.entity_code WHEN 0 THEN 'unspecified' WHEN 1 THEN 'alert' WHEN 2 THEN 'calendar' WHEN 3 THEN 'definition' WHEN 4 THEN 'job' WHEN 5 THEN 'namespace' WHEN 6 THEN 'tenant' WHEN 7 THEN 'worker' END AS entity,
    t.entity_code,
    t.entity_id,
    t.tag_name,
    t.tag_value,
    t.tag_value_search
FROM {{schema}}.tags AS t;

DROP VIEW IF EXISTS {{schema}}.workers_view;
CREATE VIEW {{schema}}.workers_view AS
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
    strftime('%Y-%m-%dT%H:%M:%fZ', w.last_seen_at_utc / 1000.0, 'unixepoch') AS last_seen_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', w.expires_at_utc / 1000.0, 'unixepoch') AS expires_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', w.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', w.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    w.version
FROM {{schema}}.workers AS w
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = w.namespace_id;


INSERT INTO {{schema}}.migrations (name, content_hash)
VALUES ('M20261220125055_init', {{content_hash}})
ON CONFLICT (name) DO NOTHING;
