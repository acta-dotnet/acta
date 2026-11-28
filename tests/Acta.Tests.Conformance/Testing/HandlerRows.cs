using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>Every durable row a handler can write for a job, rendered so two readings compare whole.</summary>
internal static class HandlerRows
{
    /// <summary>The job's checkpoints, steps, children and notes, and its state row when <paramref name="withState"/>.</summary>
    public static async Task<string> RenderAsync(IServiceProvider services, long jobId, bool withState, CancellationToken ct)
    {
        var db = services.GetRequiredService<IDbSession>();
        var checkpoints = await db.From<CheckpointEntity>().Where(c => c.JobId == jobId).ToListAsync(ct);
        var steps = await db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);
        var children = (await services.GetRequiredService<ExecutionOperations>().ListChildJobIdsAsync(jobId, ct)).ChildJobIds;
        var notes = await db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == EventCode.JobNoteRecorded)
            .CountAsync(ct);
        List<string> lines =
        [
            .. checkpoints
                .OrderBy(c => c.Kind)
                .ThenBy(c => c.CheckpointName, StringComparer.Ordinal)
                .Select(c =>
                    $"checkpoint {c.Kind} {c.CheckpointName} {c.Status} {Convert.ToHexString(c.Value ?? [])} v{c.Version} {c.DueAtUtc:o}"
                ),
            .. steps
                .OrderBy(s => s.StepName, StringComparer.Ordinal)
                .Select(s => $"step {s.StepName} {s.Status} v{s.Version} {s.FailureMessage}"),
            .. children.Order().Select(id => $"child {id}"),
            $"notes {notes}",
        ];
        if (withState)
        {
            var state = Assert.Single(await db.From<JobStateEntity>().Where(r => r.Id == jobId).ToListAsync(ct));
            lines.Add($"job {state.Status} e{state.ExecutionNumber} w{state.LeasedByWorkerId} v{state.Version} {state.NextRunAtUtc:o}");
        }

        return string.Join("\n", lines);
    }
}
