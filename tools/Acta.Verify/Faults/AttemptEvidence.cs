namespace Acta.Verify;

/// <summary>One lease read before killing a worker. A process may hold several jobs, each on a different attempt.</summary>
internal readonly record struct SampledAttempt(long JobId, long ExecutionNumber, int WorkerId);

/// <summary>The attempt's recorded ending and, for terminal failures, the durable effect step if present.</summary>
internal sealed record AttemptEnding(
    long JobId,
    long ExecutionNumber,
    int WorkerId,
    EventCode Code,
    string? Reason,
    string? Step,
    StepStatus? EffectStatus,
    long? Started,
    long? Recorded
)
{
    public bool Orphaned =>
        Code == EventCode.JobExecutionOrphaned && Reason is EventReason.LeaseExpired or EventReason.ProcessEnded && WorkerId > 0;
}

/// <summary>
/// Reconcile the exact execution a kill saw with its durable ending. An execution number advancing on its own
/// proves very little: a normal retry advances it too. The workloads never reset a job, so each execution ends once.
/// </summary>
internal sealed class AttemptEvidence(IEnumerable<AttemptEnding> endings)
{
    private const string Reclaimed = "attempt-reclaimed";
    private readonly ILookup<(long, long), AttemptEnding> _ends = endings.ToLookup(e => (e.JobId, e.ExecutionNumber));

    /// <summary>The ledger includes system slots and claims invisible at the kill. Every orphan belongs to one group.</summary>
    public static Check OrphanBalance(IReadOnlyDictionary<string, Metric> metrics, IReadOnlyDictionary<string, double> ledger)
    {
        var sampled = metrics.GetValueOrDefault("reclaimed_attempts")?.Value;
        var missed = metrics.GetValueOrDefault("unsampled_orphans")?.Value;
        var system = ledger.GetValueOrDefault("system_orphans", double.NaN);
        var total = ledger.GetValueOrDefault("orphaned_attempts", double.NaN);
        return new(
            "orphan-accounting",
            "trial",
            sampled + missed + system == total,
            $"Sampled={sampled}, unsampled={missed}, system={system}, ledger={total}."
        );
    }

    /// <summary>A kill earns coverage once. Each of its sampled attempts still owes its own ending.</summary>
    public (int Kills, List<string> Keys, int Finished, int UnsampledOrphans, int Unexplained) Reconcile(
        IEnumerable<(int Kill, SampledAttempt Attempt)> samples,
        IReadOnlyDictionary<long, DurableRow> rows,
        List<Check> checks
    )
    {
        HashSet<(long, long)> seen = [];
        HashSet<int> kills = [];
        List<string> keys = [];
        var finished = 0;
        var unexplained = 0;
        foreach (var (kill, sample) in samples)
        {
            var row = rows.GetValueOrDefault(sample.JobId);
            var check = Account(sample, row, kill);
            if (!seen.Add((sample.JobId, sample.ExecutionNumber)))
            {
                check = new("duplicate-sample", check.Identity, false, "Two kills observed the same execution.");
            }
            checks.Add(check);
            if (!check.Passed)
            {
                unexplained++;
                continue;
            }
            if (check.Code == Reclaimed)
            {
                kills.Add(kill);
                keys.Add(row!.Key);
            }
            else
            {
                finished++;
            }
        }

        // A claim already sent to the server can commit after the sample, and no row here is a recurring system
        // job, so each earlier execution still owes an ending, even without a sample.
        var unsampledOrphans = 0;
        foreach (var row in rows.Values)
        {
            for (long n = 1; n < row.ExecutionNumber; n++)
            {
                if (seen.Contains((row.JobId, n)))
                {
                    continue;
                }
                var group = _ends[(row.JobId, n)];
                var end = group.Count() == 1 ? group.First() : null;
                var valid =
                    end?.Orphaned == true || end is { WorkerId: > 0, Code: EventCode.JobExecutionFailed or EventCode.JobExecutionYielded };
                checks.Add(
                    new(
                        "unsampled-attempt",
                        $"job-{row.JobId}/execution-{n}",
                        valid,
                        $"{row.Key}, endings={group.Count()}, event={end?.Code}, worker={end?.WorkerId}, reason={end?.Reason}."
                    )
                );
                if (end?.Orphaned == true)
                {
                    unsampledOrphans++;
                }
                if (!valid)
                {
                    unexplained++;
                    // Bound the walk even on a corrupted execution counter. The first gap identifies the job.
                    break;
                }
            }
        }
        return (kills.Count, keys, finished, unsampledOrphans, unexplained);
    }

    public Check Account(SampledAttempt sample, DurableRow? row, int? kill, bool requireReclaim = false)
    {
        var (id, execution, worker) = sample;
        var target = kill.HasValue ? $"kill-{kill}" : "pause";
        var identity = $"{target}/job-{id}/execution-{execution}/worker-{worker}";
        var ends = _ends[(id, execution)];
        if (row is null || row.JobId != id || ends.Count() != 1)
        {
            return new(
                "attempt-ending",
                identity,
                false,
                $"Job found={row?.JobId == id}, recorded endings={ends.Count()}. Expected one of each."
            );
        }

        var end = ends.First();
        var detail =
            $"{row.Key}, {end.Code} on worker {end.WorkerId}, reason={end.Reason ?? "none"}, final execution={row.ExecutionNumber}.";
        if (worker <= 0 || worker != end.WorkerId)
        {
            return new("attempt-owner", identity, false, detail);
        }
        if (requireReclaim || end.Code == EventCode.JobExecutionOrphaned)
        {
            return new(Reclaimed, identity, end.Orphaned && row.ExecutionNumber > execution, detail);
        }

        // A paused process can already have sent a completion to the server. Account for the race without
        // crediting a busy reclaim. A worker held at an explicit barrier cannot have sent a completion.
        var finished = end.Code switch
        {
            EventCode.JobExecutionSucceeded => row.ExecutionNumber == execution && row.Status == (int)JobStatus.Succeeded,
            EventCode.JobFailed => row.ExecutionNumber == execution && row.Status == (int)JobStatus.Failed,
            EventCode.JobExecutionFailed or EventCode.JobExecutionYielded => row.ExecutionNumber > execution,
            _ => false,
        };
        return new("attempt-finished", identity, finished, detail);
    }

    /// <summary>
    /// Only the effect's interrupted start can explain a failed charge. Another kill may separate the attempt
    /// that marked the step Interrupted from the one that finally recorded the job failure.
    /// </summary>
    public Check InterruptedEffect(DurableRow job)
    {
        var terminal = _ends[(job.JobId, job.ExecutionNumber)];
        var failure = terminal.Count() == 1 ? terminal.First() : null;
        var valid =
            job.Status == (int)JobStatus.Failed
            && failure
                is {
                    Code: EventCode.JobFailed,
                    WorkerId: > 0,
                    Reason: EventReason.StepInterrupted,
                    Step: "effect",
                    EffectStatus: StepStatus.Interrupted,
                    Started: long start,
                    Recorded: long recorded
                }
            && start > 0
            && start < recorded
            && recorded <= job.ExecutionNumber
            && Orphaned(job.JobId, start);
        return new(
            "at-most-once-interruption",
            job.Key,
            valid,
            $"Job {job.JobId}, execution {job.ExecutionNumber}, endings={terminal.Count()}, reason={failure?.Reason ?? "none"}, "
                + $"step={failure?.Step ?? "none"}, effect={failure?.EffectStatus}, "
                + $"started={failure?.Started}, recorded={failure?.Recorded}."
        );
    }

    private bool Orphaned(long jobId, long execution)
    {
        var initial = _ends[(jobId, execution)];
        return initial.Count() == 1 && initial.First().Orphaned;
    }
}
