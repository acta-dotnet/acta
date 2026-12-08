using System.Text.Json.Serialization;

namespace Acta.AspNetCore;

/// <summary>
/// Everything the job page shows, in one answer: the job, the first page of its checkpoints, its explanation and lineage, the
/// schedules that fire it, and the workers that can claim it. A part that does not apply is absent or empty, and each capped list
/// comes with its total. It carries no payload body: the job states its input's and result's format and size.
/// </summary>
internal sealed class GetJobDetailResponse
{
    /// <summary>The job.</summary>
    public GetJobResponse Job { get; init; }

    /// <summary>The first page of the job's checkpoints, with their total.</summary>
    public ListJobCheckpointsResponse Checkpoints { get; init; }

    /// <summary>The explanation of the job's current state.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExplainJobResponse? Explain { get; init; }

    /// <summary>The job's lineage map.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GetJobLineageMapResponse? Lineage { get; init; }

    /// <summary>The first page of the schedules of the job's definition; empty when it has none.</summary>
    public IReadOnlyList<ListSchedulesItem> Schedules { get; init; }

    /// <summary>How many schedules the definition has, so a caller can tell a complete list from a first page.</summary>
    public long? SchedulesTotal { get; init; }

    /// <summary>The retry budget in force for the job's definition; absent when the definition is gone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxAttemptsEffective { get; init; }

    /// <summary>
    /// The full name of the type the job's definition declares it returns, as its code spells it; null when it
    /// declares none, or the definition is gone.
    /// </summary>
    public string? ResultTypeName { get; init; }

    /// <summary>The first page of the namespace's workers while the job is claimable; absent otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ListWorkersItem>? Workers { get; init; }

    /// <summary>How many such workers there are; absent with workers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? WorkersTotal { get; init; }

    public GetJobDetailResponse(
        GetJobResponse Job,
        ListJobCheckpointsResponse Checkpoints,
        ExplainJobResponse? Explain,
        GetJobLineageMapResponse? Lineage,
        IReadOnlyList<ListSchedulesItem> Schedules,
        long? SchedulesTotal,
        int? MaxAttemptsEffective,
        string? ResultTypeName,
        IReadOnlyList<ListWorkersItem>? Workers,
        long? WorkersTotal
    )
    {
        this.Job = Job;
        this.Checkpoints = Checkpoints;
        this.Explain = Explain;
        this.Lineage = Lineage;
        this.Schedules = Schedules;
        this.SchedulesTotal = SchedulesTotal;
        this.MaxAttemptsEffective = MaxAttemptsEffective;
        this.ResultTypeName = ResultTypeName;
        this.Workers = Workers;
        this.WorkersTotal = WorkersTotal;
    }

    /// <summary>
    /// The dashboard walked the same child cap; keep it here so the lineage panel is unchanged.
    /// </summary>
    private const int ChildLimit = 100;

    /// <summary>The definition's schedules the detail carries; the schedules list pages the rest.</summary>
    internal const int SchedulePageSize = 100;

    /// <summary>The namespace's workers the detail carries while the job is claimable; the workers list pages the rest.</summary>
    internal const int WorkerPageSize = 50;

    /// <summary>
    /// Compose the detail from the individual reads in two bounded waves of up to three concurrent reads so the screen
    /// cuts latency without saturating small connection pools. Every read is addressed by the already-resolved id, and
    /// eligible workers are fetched only while the job is claimable.
    /// </summary>
    public static async Task<GetJobDetailResponse> ComposeAsync(IJobs jobs, GetJobResponse job, CancellationToken ct)
    {
        var byId = JobLookup.ById(job.JobId);

        // Wave 1 (3 reads): checkpoints, explain, and lineage.
        var checkpointsTask = jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(byId, IncludeTotal: true), ct);
        var explainTask = jobs.ExplainAsync(byId, ct);
        var lineageTask = jobs.GetLineageMapAsync(byId, new GetJobLineageMapOptions(ChildLimit), ct);
        await Task.WhenAll(checkpointsTask, explainTask, lineageTask);

        // Wave 2 (2-3 reads): schedules, definition, and (only when claimable) workers.
        var schedulesTask = jobs.Schedules.ListAsync(
            new ListSchedulesQuery(
                JobNamespace: job.JobNamespace,
                JobName: job.JobName,
                LiveOnly: false,
                PageSize: SchedulePageSize,
                IncludeTotal: true
            ),
            ct
        );
        var definitionTask = jobs.Definitions.GetAsync(job.JobNamespace, job.JobName, ct);
        // Every worker in the namespace, not just the live ones: the "why isn't this running?" panel
        // needs the whole set to tell "no workers at all" from "workers, none of them active".
        Task<ListWorkersResponse>? workersTask =
            job.Status == JobStatusCode.Ready
                ? jobs.Workers.ListAsync(
                    new ListWorkersQuery(JobNamespace: job.JobNamespace, PageSize: WorkerPageSize, IncludeTotal: true),
                    ct
                )
                : null;
        if (workersTask is not null)
        {
            await Task.WhenAll(schedulesTask, definitionTask, workersTask);
        }
        else
        {
            await Task.WhenAll(schedulesTask, definitionTask);
        }

        var checkpoints = checkpointsTask.Result;
        var explain = explainTask.Result;
        var lineage = lineageTask.Result;
        var schedules = schedulesTask.Result;
        var definition = definitionTask.Result;
        var workers = workersTask?.Result;

        return new GetJobDetailResponse(
            job,
            checkpoints,
            explain,
            lineage,
            schedules.Items,
            schedules.TotalCount,
            definition?.MaxAttemptsEffective,
            definition?.ResultTypeName,
            workers?.Items,
            workers?.TotalCount
        );
    }
}
