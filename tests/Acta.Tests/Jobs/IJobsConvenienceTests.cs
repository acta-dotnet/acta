using System.Globalization;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>
/// Convenience signatures and try-get reads on <see cref="IJobs"/> and the domain facades:
/// pre-write timeout validation and option forwarding on all three <see cref="IJobs.CallAsync"/> overloads,
/// tuple try-reads on inputs/variables/step results, and parameterless domain lists.
/// </summary>
public sealed class IJobsConvenienceTests
{
    private static readonly string Ns = TestJobsManifest.Descriptors.JobNamespace;

    [Fact]
    public async Task CallAsync_rejects_non_positive_timeout_before_any_enqueue()
    {
        var jobs = ScriptedSession.Unreachable.GetRequiredService<IJobs>();
        var ct = TestContext.Current.CancellationToken;

        var zeroInput = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            jobs.CallAsync(new AddNumbers(1, 2), TimeSpan.Zero, ct: ct)
        );
        var negativeInput = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            jobs.CallAsync(new AddNumbers(1, 2), TimeSpan.FromMilliseconds(-1), ct: ct)
        );
        var zeroVoidCall = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            jobs.CallAsync(TestJobsManifest.Cancellable(), TimeSpan.Zero, ct: ct)
        );
        var zeroTypedCall = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            jobs.CallAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), TimeSpan.Zero, ct: ct)
        );

        Assert.Equal("timeout", zeroInput.ParamName);
        Assert.Equal("timeout", negativeInput.ParamName);
        Assert.Equal("timeout", zeroVoidCall.ParamName);
        Assert.Equal("timeout", zeroTypedCall.ParamName);
    }

    [Fact]
    public async Task CallAsync_overloads_apply_configure_and_return_terminal_outcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobRef = JobRef.New();
        IJobPayloadSerializer? json = null;
        var currentJobName = "add-numbers";

        var session = new ScriptedSession(call =>
            call.Stem switch
            {
                "EnqueueJob" => new EnqueueJobRow(0, 7, jobRef, EnqueueJobAction.Inserted),
                "GetJob" => SucceededSnapshot(jobRef, currentJobName),
                "GetJobResult" => new GetJobResultRow(
                    Ns,
                    "add-numbers",
                    JobPayloadFormat.Json.Id,
                    json!.Serialize(new AddNumbersResult(9)).Data
                ),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        using var services = session.Services();
        json = services.GetRequiredService<IJobPayloadSerializerRegistry>().Resolve(JobPayloadFormat.Json.Id);
        var jobs = services.GetRequiredService<IJobs>();

        var inputOutcome = await jobs.CallAsync(
            new AddNumbers(2, 3),
            timeout: TimeSpan.FromSeconds(5),
            configure: static o => o.CorrelationKey("corr-input"),
            ct: ct
        );
        Assert.True(inputOutcome.Succeeded);
        Assert.Equal(jobRef, inputOutcome.JobRef);

        currentJobName = "cancellable";
        var callOutcome = await jobs.CallAsync(
            TestJobsManifest.Cancellable(),
            timeout: TimeSpan.FromSeconds(5),
            configure: static o => o.CorrelationKey("corr-call"),
            ct: ct
        );
        Assert.True(callOutcome.Succeeded);
        Assert.Equal(jobRef, callOutcome.JobRef);

        currentJobName = "add-numbers";
        var typedOutcome = await jobs.CallAsync(
            TestJobsManifest.AddNumbers(new AddNumbers(4, 5)),
            timeout: TimeSpan.FromSeconds(5),
            configure: static o => o.CorrelationKey("corr-typed"),
            ct: ct
        );
        Assert.Equal(new AddNumbersResult(9), typedOutcome.ValueOrThrow());

        var enqueues = session.Calls.Where(static c => c.Stem == "EnqueueJob").ToArray();
        Assert.Equal(3, enqueues.Length);
        Assert.Equal(
            ("add-numbers", "corr-input"),
            ((string?)enqueues[0].Parameters["p_job_name"], (string?)enqueues[0].Parameters["p_correlation_key"])
        );
        Assert.Equal(
            ("cancellable", "corr-call"),
            ((string?)enqueues[1].Parameters["p_job_name"], (string?)enqueues[1].Parameters["p_correlation_key"])
        );
        Assert.Equal(0L, Convert.ToInt64(enqueues[1].Parameters["p_input_format_id"], CultureInfo.InvariantCulture));
        Assert.Equal(
            ("add-numbers", "corr-typed"),
            ((string?)enqueues[2].Parameters["p_job_name"], (string?)enqueues[2].Parameters["p_correlation_key"])
        );
    }

    [Fact]
    public async Task TryGetInputAsync_distinguishes_present_absent_and_mismatched_inputs()
    {
        var ct = TestContext.Current.CancellationToken;
        GetJobInputRow? nextRow = null;
        var session = new ScriptedSession(call => call.Stem == "GetJobInput" ? nextRow : throw new NotSupportedException(call.Stem));
        using var services = session.Services();
        var json = services.GetRequiredService<IJobPayloadSerializerRegistry>().Resolve(JobPayloadFormat.Json.Id);
        var jobs = services.GetRequiredService<IJobs>();
        var inputPayload = json.Serialize(new AddNumbers(3, 4));

        nextRow = new GetJobInputRow(Ns, "add-numbers", inputPayload.Format.Id, inputPayload.Data.ToArray());
        var (found, decoded) = await jobs.TryGetInputAsync<AddNumbers>(JobLookup.ById(7), ct);
        Assert.True(found);
        Assert.Equal(new AddNumbers(3, 4), decoded);

        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.TryGetInputAsync<Echo>(JobLookup.ById(7), ct));

        nextRow = new GetJobInputRow(Ns, "cancellable", JobPayloadFormat.None.Id, null);
        var (noInputFound, noInputValue) = await jobs.TryGetInputAsync<AddNumbers>(JobLookup.ById(7), ct);
        Assert.False(noInputFound);
        Assert.Null(noInputValue);

        nextRow = null;
        var (missingFound, missingValue) = await jobs.TryGetInputAsync<AddNumbers>(JobLookup.ById(7), ct);
        Assert.False(missingFound);
        Assert.Null(missingValue);
    }

    [Fact]
    public async Task TryGetVariableAsync_and_TryGetStepResultAsync_preserve_defaults_and_validate_names()
    {
        var ct = TestContext.Current.CancellationToken;
        var unreachableJobs = ScriptedSession.Unreachable.GetRequiredService<IJobs>();
        await Assert.ThrowsAsync<ArgumentException>(() => unreachableJobs.TryGetVariableAsync<int>(JobLookup.ById(7), "sys.progress", ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            unreachableJobs.TryGetStepResultAsync<int>(JobLookup.ById(7), "sys.progress", ct)
        );

        CheckpointValue? nextVariable = null;
        GetJobStepResultOrDefaultRow? nextStep = null;
        var session = new ScriptedSession(call =>
            call.Stem switch
            {
                "GetJobVariableOrDefault" => nextVariable,
                "GetJobStepResultOrDefault" => nextStep,
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        using var services = session.Services();
        var json = services.GetRequiredService<IJobPayloadSerializerRegistry>().Resolve(JobPayloadFormat.Json.Id);
        var jobs = services.GetRequiredService<IJobs>();

        var zero = json.Serialize(0);
        var falseValue = json.Serialize(false);

        nextVariable = new CheckpointValue(zero.Format.Id, zero.Data.ToArray(), 1);
        Assert.Equal((true, 0), await jobs.TryGetVariableAsync<int>(JobLookup.ById(7), "count", ct));

        nextVariable = new CheckpointValue(falseValue.Format.Id, falseValue.Data.ToArray(), 1);
        Assert.Equal((true, false), await jobs.TryGetVariableAsync<bool>(JobLookup.ById(7), "flag", ct));

        var emptyString = json.Serialize("");
        nextVariable = new CheckpointValue(emptyString.Format.Id, emptyString.Data.ToArray(), 1);
        Assert.Equal((true, ""), await jobs.TryGetVariableAsync<string>(JobLookup.ById(7), "note", ct));

        // Null stores nothing in Acta, so a format-0 or JSON-null row reports Found = false.
        nextVariable = new CheckpointValue(JobPayloadFormat.Json.Id, "null"u8.ToArray(), 1);
        Assert.Equal((false, (string?)null), await jobs.TryGetVariableAsync<string?>(JobLookup.ById(7), "note", ct));

        nextVariable = null;
        Assert.Equal((false, 0), await jobs.TryGetVariableAsync<int>(JobLookup.ById(7), "absent", ct));
        Assert.Equal((false, false), await jobs.TryGetVariableAsync<bool>(JobLookup.ById(7), "absent", ct));

        nextStep = new GetJobStepResultOrDefaultRow(zero.Format.Id, zero.Data.ToArray());
        Assert.Equal((true, 0), await jobs.TryGetStepResultAsync<int>(JobLookup.ById(7), "step-zero", ct));

        nextStep = new GetJobStepResultOrDefaultRow(falseValue.Format.Id, falseValue.Data.ToArray());
        Assert.Equal((true, false), await jobs.TryGetStepResultAsync<bool>(JobLookup.ById(7), "step-false", ct));

        nextStep = null;
        Assert.Equal((false, 0), await jobs.TryGetStepResultAsync<int>(JobLookup.ById(7), "absent", ct));
        Assert.Equal((false, false), await jobs.TryGetStepResultAsync<bool>(JobLookup.ById(7), "absent", ct));
    }

    [Fact]
    public async Task TryGetProgressAsync_tells_a_reported_zero_from_none()
    {
        var ct = TestContext.Current.CancellationToken;
        GetJobCheckpointValueRow? stored = null;
        var session = new ScriptedSession(call =>
            call.Stem == "GetJobCheckpointValue" ? stored : throw new NotSupportedException(call.Stem)
        );
        using var services = session.Services();
        var jobs = services.GetRequiredService<IJobs>();

        Assert.Equal((false, 0), await jobs.TryGetProgressAsync<int>(JobLookup.ById(7), ct));
        Assert.Null(await jobs.GetProgressOrDefaultAsync<int?>(JobLookup.ById(7), ct));

        stored = new GetJobCheckpointValueRow(JobPayloadFormat.Json.Id, DateTime.UnixEpoch, "0"u8.ToArray());
        Assert.Equal((true, 0), await jobs.TryGetProgressAsync<int>(JobLookup.ById(7), ct));
        Assert.Equal(0, await jobs.GetProgressOrDefaultAsync<int?>(JobLookup.ById(7), ct));

        // A JSON-null row is none, as for a variable.
        stored = new GetJobCheckpointValueRow(JobPayloadFormat.Json.Id, DateTime.UnixEpoch, "null"u8.ToArray());
        Assert.Equal((false, (string?)null), await jobs.TryGetProgressAsync<string?>(JobLookup.ById(7), ct));
    }

    [Fact]
    public async Task Domain_list_and_overview_reads_accept_omitted_query()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new ScriptedSession(call =>
            call.Stem switch
            {
                "ListJobs" => ((IReadOnlyList<ListJobsItem>)[], (long?)null),
                "ListSchedules" => ((IReadOnlyList<ListSchedulesItem>)[], (long?)null),
                "ListDefinitions" => ((IReadOnlyList<ListDefinitionsItem>)[], (long?)null),
                "ListWorkers" => ((IReadOnlyList<ListWorkersItem>)[], (long?)null),
                "ListAlerts" => ((IReadOnlyList<ListAlertsItem>)[], (long?)null),
                "ListTenants" => ((IReadOnlyList<ListTenantsItem>)[], (long?)null),
                "ListNamespaces" => ((IReadOnlyList<ListNamespacesItem>)[], (long?)null),
                "ListCalendars" => ((IReadOnlyList<ListCalendarsItem>)[], (long?)null),
                "ListEvents" => ((IReadOnlyList<ListEventsItem>)[], (long?)null),
                "GetOverview" => null,
                "GetLedger" => null,
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        using var services = session.Services();
        var jobs = services.GetRequiredService<IJobs>();

        Assert.Empty((await jobs.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Schedules.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Definitions.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Workers.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Alerts.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Tenants.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Namespaces.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Calendars.ListAsync(ct: ct)).Items);
        Assert.Empty((await jobs.Ledger.ListEventsAsync(ct: ct)).Items);
        Assert.Equal(0, (await jobs.Ledger.GetOverviewAsync(ct: ct)).ReadyCount);
        var ledgers = await jobs.Ledger.ListAsync(ct: ct);
        Assert.True(Assert.Single(ledgers.Items).IsHome);

        string[] expectedStems =
        [
            "ListJobs",
            "ListSchedules",
            "ListDefinitions",
            "ListWorkers",
            "ListAlerts",
            "ListTenants",
            "ListNamespaces",
            "ListCalendars",
            "ListEvents",
            "GetOverview",
            "GetLedger",
        ];
        Assert.Equal(expectedStems, session.Calls.Select(static c => c.Stem));
    }

    private static GetJobResponse SucceededSnapshot(JobRef jobRef, string jobName)
    {
        var now = DateTime.UtcNow;
        return new GetJobResponse(
            JobId: 7,
            JobRef: jobRef,
            Kind: JobKind.Ordinary,
            JobNamespace: Ns,
            DefinitionId: 1,
            JobName: jobName,
            LineageRootJobId: null,
            LineageRootJobRef: null,
            ParentJobId: null,
            ParentJobRef: null,
            TenantId: null,
            TenantName: null,
            IdempotencyKey: null,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: 0,
            InputByteLength: null,
            ResultFormatId: 0,
            ResultByteLength: null,
            Status: JobStatus.Succeeded,
            Priority: JobPriority.Normal,
            Lane: null,
            BlockedBehindJobId: null,
            BlockedBehindJobRef: null,
            NextRunAtUtc: null,
            ExecutionNumber: 1,
            FailureCount: 0,
            LeasedByWorkerId: null,
            LeaseExpiresAtUtc: null,
            RetentionUntilUtc: null,
            CreatedAtUtc: now,
            ModifiedAtUtc: now,
            LeasedByWorkerRef: null,
            Version: 1
        );
    }
}
