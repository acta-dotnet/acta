using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Schema;

/// <summary>
/// Conformance for the operator views' shape. The views are what an operator queries, and they are stable from 1.0:
/// a query written against one provider reads the same columns, in the same order, on another.
/// </summary>
[ConformanceSpec(
    "operator-views.columns",
    "Operator views return the same columns in the same order on every provider",
    Area = "Schema",
    Contract = "Each operator view returns exactly its pinned columns, in order, on every provider."
)]
[Deploys("add-numbers", "lane-defined", "policy-probe", "tenant-required-probe")]
public sealed class OperatorViewSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<OperatorViewSpec>>
{
    // One entry per view: the columns it returns, in order, separated by spaces.
    private static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["alerts_view"] =
            "alert_id alert_ref namespace_name job_id job_ref definition_id definition_name alert_severity "
            + "alert_severity_code alert_kind alert_kind_code title alert_message channel_name deduplication_key "
            + "occurrence_count resolved_at_utc acknowledged_at_utc delivery_status delivery_status_code retry_count "
            + "retry_after_utc created_at_utc modified_at_utc version",
        ["calendars_view"] =
            "calendar_id namespace_name calendar_name version calendar_role calendar_role_code definition_text content_hash "
            + "calendar_status calendar_status_code created_at_utc published_at_utc modified_at_utc",
        ["checkpoints_view"] =
            "job_id job_ref namespace_name definition_name checkpoint_kind checkpoint_kind_code checkpoint_name "
            + "checkpoint_status checkpoint_status_code due_at_utc value_format value_text execution_number created_at_utc "
            + "modified_at_utc version",
        ["definitions_view"] =
            "definition_id namespace_name definition_name definition_status definition_status_code definition_hash "
            + "created_deployment_version input_type_name input_format_name result_type_name result_format_name tenant_requirement "
            + "tenant_requirement_code manifest input_template_json job_priority_effective "
            + "job_priority_code job_priority_code_override job_priority_code_effective max_attempts max_attempts_override "
            + "max_attempts_effective concurrency_limit concurrency_limit_override concurrency_limit_effective rate_limit "
            + "rate_limit_override rate_limit_effective rate_name lane_name backoff backoff_override backoff_effective "
            + "execution_timeout_seconds "
            + "execution_timeout_seconds_override execution_timeout_seconds_effective deadline_seconds deadline_seconds_override "
            + "deadline_seconds_effective deadline_behavior_effective deadline_behavior_code deadline_behavior_code_override "
            + "deadline_behavior_code_effective retention_seconds retention_seconds_override retention_seconds_effective "
            + "event_recording_effective event_recording_code event_recording_code_override event_recording_code_effective "
            + "alert_profile_effective alert_profile_code alert_profile_code_override alert_profile_code_effective "
            + "firing_failure_policy firing_failure_policy_code scheduled_delivery scheduled_delivery_code default_input_format "
            + "default_input_text alert_channel_name alert_channel_name_override alert_channel_name_effective runbook_url "
            + "runbook_url_override runbook_url_effective display_name display_name_override display_name_effective description "
            + "description_override description_effective created_at_utc modified_at_utc version",
        ["deployments_view"] = "namespace_name deployment_version created_at_utc",
        ["events_view"] =
            "event_id created_at_utc namespace_name namespace_id entity entity_code entity_id event event_code definition_id "
            + "definition_name tenant_id tenant_name lineage_root_job_id lineage_root_job_ref worker_id worker_ref execution_number "
            + "duration_ms wait_ms event_message actor details_format details_text",
        ["jobs_view"] =
            "job_id job_ref namespace_name definition_name job_kind job_kind_code job_status job_status_code "
            + "idempotency_key correlation_key concurrency_key lane_name lane_position parent_job_id lineage_root_job_id "
            + "lineage_root_job_ref tenant_id tenant_name schedule_id job_priority job_priority_code input_format input_text "
            + "event_recording event_recording_code result_format result_text next_run_at_utc execution_number failure_count "
            + "leased_by_worker_id leased_by_worker_host_name lease_expires_at_utc retention_until_utc created_at_utc "
            + "modified_at_utc version",
        ["schedules_view"] =
            "schedule_id namespace_name job_id job_ref definition_id definition_name schedule_name schedule_origin "
            + "schedule_origin_code expression time_zone_id expression_kind expression_kind_code misfire_strategy "
            + "misfire_strategy_code interval_anchor_at_utc scheduled_delivery scheduled_delivery_code max_outstanding "
            + "full_behavior full_behavior_code expire_after_seconds expire_action expire_action_code "
            + "availability_calendar_name start_at_utc end_before_utc tenant_name input_format input_text schedule_status "
            + "schedule_status_code paused_until_utc next_occurrence_at_utc next_evaluation_at_utc evaluation_status "
            + "evaluation_status_code outstanding_count description pause_message created_at_utc modified_at_utc version",
        ["steps_view"] =
            "job_id job_ref namespace_name definition_name step_name step_status step_status_code failure_message result_format "
            + "result_text started_execution_number recorded_execution_number created_at_utc modified_at_utc version",
        ["tags_view"] = "entity entity_code entity_id tag_name tag_value tag_value_search",
        ["workers_view"] =
            "worker_id worker_ref namespace_name worker_status worker_status_code deployment_version host_name engine_version "
            + "dotnet_version process_id max_concurrent_executors last_seen_at_utc expires_at_utc created_at_utc modified_at_utc version",
    };

    [Theory(DisplayName = "An operator view returns its pinned columns in order")]
    [InlineData("alerts_view")]
    [InlineData("calendars_view")]
    [InlineData("checkpoints_view")]
    [InlineData("definitions_view")]
    [InlineData("deployments_view")]
    [InlineData("events_view")]
    [InlineData("jobs_view")]
    [InlineData("schedules_view")]
    [InlineData("steps_view")]
    [InlineData("tags_view")]
    [InlineData("workers_view")]
    public async Task View_columns(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {Db.Qualify(view)} WHERE 1 = 0";
        await using var reader = await command.ExecuteReaderAsync(ct);

        var actual = string.Join(' ', Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));

        Assert.Equal(Columns[view], actual);
    }

    [Fact(
        DisplayName = "The definitions view answers a definition's tenant rule, lane and names, and no default input where none is stored"
    )]
    public async Task Definitions_view_answers_what_the_definition_declares()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("optional", await ReadAsync("policy-probe", "tenant_requirement", ct));
        Assert.Equal("required", await ReadAsync("tenant-required-probe", "tenant_requirement", ct));
        Assert.Equal("defined-lane", await ReadAsync("lane-defined", "lane_name", ct));
        Assert.Null(await ReadAsync("policy-probe", "lane_name", ct));
        Assert.Equal("none", await ReadAsync("policy-probe", "default_input_format", ct));
        Assert.Null(await ReadAsync("policy-probe", "default_input_text", ct));
        Assert.Equal("Policy Probe", await ReadAsync("policy-probe", "display_name", ct));
        Assert.Equal("Policy Probe", await ReadAsync("policy-probe", "display_name_effective", ct));
        Assert.Equal("Probes full attribute policy persistence.", await ReadAsync("policy-probe", "description_effective", ct));
        Assert.Null(await ReadAsync("add-numbers", "display_name", ct));
    }

    private async Task<string?> ReadAsync(string definitionName, string column, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {column} FROM {Db.Qualify("definitions_view")} WHERE namespace_name = '{TestNamespace}' AND definition_name = '{definitionName}'";
        return await command.ExecuteScalarAsync(ct) as string;
    }
}
