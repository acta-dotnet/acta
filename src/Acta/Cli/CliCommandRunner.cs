using System.Diagnostics;
using System.Text;

namespace Acta;

/// <summary>
/// Executes one parsed CLI command against the IJobs facade and writes the outcome. Returns the
/// process exit code: 0 applied/found, 1 rejected/failed, 2 not found, 64 usage error; the host
/// answers 130 for a cancelled run.
/// </summary>
internal sealed partial class CliCommandRunner(
    IJobs jobs,
    IReadOnlyList<WorkerRuntime> runtimes,
    IReadOnlyList<string> namespaces,
    TextWriter output,
    TextWriter error,
    LedgerRegistry? ledgers = null,
    IClockOperations? clock = null,
    IJobPayloadSerializerRegistry? serializers = null,
    JobRequestRouting? routing = null
)
{
    internal const int ExitOk = 0;
    internal const int ExitRejected = 1;
    internal const int ExitNotFound = 2;
    internal const int ExitUsage = 64;
    internal const int ExitCancelled = 130;

    private const string IdPrefix = "id:";

    private static readonly TimeSpan HeartbeatPumpInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DebugClaimRetryBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DebugClaimRetryDelay = TimeSpan.FromMilliseconds(25);

    public async Task<int> RunAsync(CliCommand command, CancellationToken ct)
    {
        if (command.Verb == CliVerb.Help)
        {
            CliOutput.WriteUsage(output, namespaces);
            return ExitOk;
        }

        if (
            command.Verb
            is CliVerb.ScheduleList
                or CliVerb.ScheduleGet
                or CliVerb.ScheduleUpsert
                or CliVerb.ScheduleRemove
                or CliVerb.ScheduleTrigger
                or CliVerb.SchedulePreview
        )
        {
            return await RunNounAsync(RunScheduleAsync, command, ct);
        }

        if (command.Verb is CliVerb.SequenceList or CliVerb.SequenceGet or CliVerb.SequenceEnsure)
        {
            return await RunNounAsync(RunSequenceAsync, command, ct);
        }

        if (command.Verb == CliVerb.Enqueue)
        {
            return await EnqueueAsync(command, ct);
        }

        var read = command.IsRead;
        if (command.Target is null)
        {
            await error.WriteLineAsync(
                read
                    ? "Job target is missing: pass a job ref, an idempotency key, or id:<n>."
                    : "Job target is missing: a control takes the job ref or idempotency key of its job."
            );
            return ExitUsage;
        }

        if (!TryBuildLookup(command, read, out var lookup, out var usageError))
        {
            await error.WriteLineAsync(usageError);
            return ExitUsage;
        }

        // The ledger loads once the command is known to be well formed, so a usage error reads nothing; every ref the
        // verb prints is then addressed to it, and a database the host is not configured for is refused.
        ledgers?.Check(await jobs.Ledger.GetAsync(ct));

        // One resolution up front, so every verb addresses the row by its already-resolved internal id
        // and prints the job's public ref - whichever of ref, idempotency key, or id the operator typed.
        GetJobResponse? snapshot;
        if (lookup is { } named)
        {
            snapshot = await jobs.GetAsync(named, ct);
        }
        else
        {
            var found = await FindByTextAsync(command.Target, command.Namespace, ct);
            if (found.Count > 1)
            {
                await error.WriteLineAsync($"'{command.Target}' names {found.Count} jobs. Give the ref of the one you mean:");
                foreach (var (candidate, what) in found)
                {
                    await error.WriteLineAsync($"  {candidate.JobRef}  {what}");
                }
                return ExitUsage;
            }

            snapshot = found.FirstOrDefault().Job;
        }

        if (snapshot is null)
        {
            return await NotFoundAsync(lookup?.NotFoundHint());
        }

        var job = JobLookup.ById(snapshot.JobId);
        var jobRef = snapshot.JobRef;
        var actor = command.Actor ?? Environment.UserName;

        return command.Verb switch
        {
            CliVerb.Info => Info(snapshot, command.Json),
            CliVerb.Status => await StatusAsync(job, jobRef, command.Json, ct),
            CliVerb.Input => await InputAsync(job, ct),
            CliVerb.Result => await ResultAsync(job, ct),
            CliVerb.Cancel => Control("cancel", jobRef, await jobs.As(actor).CancelAsync(job, command.Reason, ct: ct), command.Json),
            CliVerb.Pause => Control("pause", jobRef, await jobs.As(actor).PauseAsync(job, command.Reason, ct: ct), command.Json),
            CliVerb.Resume => Control("resume", jobRef, await jobs.As(actor).ResumeAsync(job, command.Reason, ct: ct), command.Json),
            CliVerb.Restart => Control(
                "restart",
                jobRef,
                await RestartAndNameFailedStepsAsync(job, () => jobs.As(actor).RestartAsync(job, command.Reason, ct: ct), ct),
                command.Json
            ),
            CliVerb.Signal => await SignalAsync(job, jobRef, command, actor, ct),
            CliVerb.ClearSignal => Control(
                "clear-signal",
                jobRef,
                await jobs.As(actor).ClearSignalAsync(job, command.SignalName!, ct),
                command.Json
            ),
            CliVerb.Debug => await DebugAsync(snapshot, command.Json, command.Break, actor, ct),
            CliVerb.Events => await EventsAsync(job, jobRef, command.Take, command.Cursor, command.Json, ct),
            CliVerb.Explain => await ExplainAsync(job, command.Json, ct),
            _ => ExitUsage,
        };
    }

    /// <summary>Runs a verb of a noun on the host's own ledger; an argument or a cursor the API refuses is a usage error.</summary>
    private async Task<int> RunNounAsync(Func<CliCommand, CancellationToken, Task<int>> run, CliCommand command, CancellationToken ct)
    {
        ledgers?.Check(await jobs.Ledger.GetAsync(ct));

        try
        {
            return await run(command, ct);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidQueryException or InvalidPageCursorException)
        {
            await error.WriteLineAsync(ex.Message);
            return ExitUsage;
        }
    }

    /// <summary>
    /// Reads a target that names one job by itself: a <c>job_...</c> target is a job ref or its address, <c>id:&lt;n&gt;</c>
    /// the internal id, and anything else answers no lookup, for <see cref="FindByTextAsync"/>. A control refuses an id,
    /// which names a job in any namespace and which a restored backup reissues, so a stale one acts on another job.
    /// An idempotency key may hold an <c>@</c>, so only a ref followed by an <c>@</c> and no ledger name is refused.
    /// </summary>
    private bool TryBuildLookup(CliCommand command, bool read, out JobLookup? job, out string? usageError)
    {
        usageError = null;
        var target = command.Target!;
        if (JobRef.TryParse(target, out var jobRef))
        {
            job = JobLookup.ByRef(jobRef);
            return true;
        }

        if (target.IndexOf('@', StringComparison.Ordinal) is > 0 and var at && JobRef.TryParse(target[..at], out _))
        {
            job = null;
            usageError =
                $"'{target}' is not a job address: after its @ comes a ledger name, a lowercase letter and at most 15 lowercase letters, digits, or hyphens, the last not a hyphen.";
            return false;
        }

        if (target.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            job = null;
            if (!read)
            {
                usageError = "A control takes a job ref or an idempotency key; id:<n> addresses a job on the read verbs only.";
                return false;
            }

            if (!long.TryParse(target.AsSpan(IdPrefix.Length), out var id) || id <= 0)
            {
                usageError = $"'{target}' is not an internal job id: id: takes a positive integer.";
                return false;
            }

            job = JobLookup.ById(id);
            return true;
        }

        job = null;
        if (command.Namespace is null && namespaces.Count == 0 && !TrySplitJobPath(target, out _, out _))
        {
            usageError = "Idempotency-key job needs --ns; this process registers no namespaces.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Every job the text names, so that one found is the job meant and several are never guessed between: the job with that
    /// idempotency key in each namespace this process registers, and the permanent job of a <c>&lt;ns&gt;/&lt;job&gt;</c> path. With
    /// a namespace given, the text is a key there and nothing else.
    /// </summary>
    private async Task<List<(GetJobResponse Job, string What)>> FindByTextAsync(string target, string? onlyNamespace, CancellationToken ct)
    {
        var found = new List<(GetJobResponse Job, string What)>();
        var (jobNamespace, jobName) = ("", "");
        var path = onlyNamespace is null && TrySplitJobPath(target, out jobNamespace, out jobName);
        // A job's name may be as long as a key, so its path can be longer than any key: such a text is a path alone.
        foreach (
            var ns in path && !KeySyntax.IsKey(target) ? []
            : onlyNamespace is null ? namespaces
            : [onlyNamespace]
        )
        {
            if (await jobs.GetAsync(JobLookup.ByIdempotencyKey(ns, target), ct) is { } keyed)
            {
                found.Add((keyed, $"the job with this idempotency key in namespace {ns}"));
            }
        }

        if (path && await jobs.GetAsync(JobLookup.Permanent(jobNamespace, jobName), ct) is { } permanent)
        {
            found.Add((permanent, $"the permanent job of {jobNamespace}/{jobName}"));
        }

        return found;
    }

    /// <summary>Splits a <c>&lt;ns&gt;/&lt;job&gt;</c> target into its two names, in their stored form; false when either is no name.</summary>
    private static bool TrySplitJobPath(string target, out string jobNamespace, out string jobName)
    {
        (jobNamespace, jobName) = ("", "");
        if (target.Split('/') is not [var ns, var job])
        {
            return false;
        }

        try
        {
            jobNamespace = NameSyntax.Canonicalize(ns, nameof(target));
            jobName = NameSyntax.Canonicalize(job, nameof(target), NameSyntax.ExtendedMaxLength);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// A signal value is passed through verbatim as a JSON payload the handler reads via
    /// WaitSignalAsync&lt;T&gt;; omitting --value raises a presence-only signal, and a value that is not one JSON
    /// value is a usage error.
    /// </summary>
    private async Task<int> SignalAsync(JobLookup job, JobRef jobRef, CliCommand command, string actor, CancellationToken ct)
    {
        JobPayload payload;
        try
        {
            payload = command.SignalValue is null
                ? JobPayload.None
                : JobPayload.FromBytes(
                    JobPayloadFormat.Json,
                    Encoding.UTF8.GetBytes(command.SignalValue),
                    JobPayload.MaxJsonDepth(serializers)
                );
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync($"--value: {ex.Message}");
            return ExitUsage;
        }

        return Control("signal", jobRef, await jobs.As(actor).RaiseSignalAsync(job, command.SignalName!, payload, ct), command.Json);
    }

    private int Control(string verb, JobRef jobRef, IJobControlResponse result, bool json)
    {
        CliOutput.WriteControl(output, verb, jobRef, result, json);
        return ExitCode(result.Action);
    }

    private static int ExitCode(ControlAction action) =>
        action switch
        {
            ControlAction.Applied or ControlAction.AlreadyInState => ExitOk,
            ControlAction.NotFound => ExitNotFound,
            _ => ExitRejected,
        };

    /// <summary>
    /// Runs the job's restart and, when it applied, names on stderr the failed at-most-once steps that will run again, and
    /// says so when the explanation held only the job's newest steps. The restart clears them, so they are read before it;
    /// a read that fails names none and stops nothing.
    /// </summary>
    private async Task<RestartJobResponse> RestartAndNameFailedStepsAsync(
        JobLookup job,
        Func<Task<RestartJobResponse>> restart,
        CancellationToken ct
    )
    {
        ExplainJobResponse? before = null;
        try
        {
            before = await jobs.ExplainAsync(job, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { }

        var response = await restart();
        var failed = string.Join(", ", (before?.Steps ?? []).Where(s => s.Status == StepStatus.Failed).Select(s => $"\"{s.Name}\""));
        if (failed.Length > 0 && response.Action == ControlAction.Applied)
        {
            await error.WriteLineAsync($"Failed at-most-once steps will run again: {failed}.");
        }
        if (before is { StepsHasMore: true } && response.Action == ControlAction.Applied)
        {
            await error.WriteLineAsync(
                $"Steps older than the newest {before.Steps.Count} were not checked: a failed at-most-once step among them will run again."
            );
        }
        return response;
    }

    private int Info(GetJobResponse snapshot, bool json)
    {
        CliOutput.WriteSnapshot(output, snapshot, json);
        return ExitOk;
    }

    /// <summary>
    /// Explains the job's durable state in plain English: resolves the target, reads the composite
    /// explain snapshot, and renders the status meaning, active wait, steps, lease/worker liveness, and
    /// recommended next actions. The read-only companion to <c>info</c> (the raw row) and <c>events</c>
    /// (the timeline).
    /// </summary>
    private async Task<int> ExplainAsync(JobLookup job, bool json, CancellationToken ct)
    {
        var explanation = await jobs.ExplainAsync(job, ct);
        if (explanation is null)
        {
            return await NotFoundAsync();
        }
        CliOutput.WriteExplanation(output, explanation, json);
        return ExitOk;
    }

    private async Task<int> StatusAsync(JobLookup job, JobRef jobRef, bool json, CancellationToken ct)
    {
        var status = (await jobs.GetStatusAsync(job, ct))?.Status;
        if (status is null)
        {
            return await NotFoundAsync();
        }
        CliOutput.WriteStatus(output, jobRef, status.Value, json);
        return ExitOk;
    }

    /// <summary>Reports a missing job, with what may have happened to it when the operator typed a ref Acta minted.</summary>
    private async Task<int> NotFoundAsync(string? hint = null)
    {
        await error.WriteLineAsync("job not found");
        if (hint is not null)
        {
            await error.WriteLineAsync(hint);
        }
        return ExitNotFound;
    }

    /// <summary>
    /// Whether the job still exists. The verbs resolve their target up front, but a retention
    /// sweep can delete the row before the verb's own read lands - and an absent row and an
    /// absent payload are the same <c>null</c> to <c>GetInputAsync</c> and <c>GetResultAsync</c>. Probed only when the
    /// output would otherwise be empty, so the happy path still costs one read.
    /// </summary>
    private async Task<bool> StillExistsAsync(JobLookup job, CancellationToken ct) => await jobs.GetStatusAsync(job, ct) is not null;

    private async Task<int> InputAsync(JobLookup job, CancellationToken ct) =>
        await PayloadAsync(job, (await jobs.GetInputAsync(job, ct))?.Input, "(no input)", ct);

    private async Task<int> ResultAsync(JobLookup job, CancellationToken ct) =>
        await PayloadAsync(job, (await jobs.GetResultAsync(job, ct))?.Result, "(no result)", ct);

    /// <summary>Prints a stored payload alone on stdout, JSON as its text and any other format as base64.</summary>
    private async Task<int> PayloadAsync(JobLookup job, JobPayload? payload, string none, CancellationToken ct)
    {
        if (payload is null || payload.Value.IsNone)
        {
            // "No payload" and "no job" both arrive as null here; only the second is an error.
            if (!await StillExistsAsync(job, ct))
            {
                return await NotFoundAsync();
            }

            await output.WriteLineAsync(none);
            return ExitOk;
        }

        var value = payload.Value;
        if (value.Format == JobPayloadFormat.Json)
        {
            await output.WriteLineAsync(Encoding.UTF8.GetString(value.Data.Span));
        }
        else
        {
            await output.WriteLineAsync(Convert.ToBase64String(value.Data.Span));
        }
        return ExitOk;
    }

    /// <summary>
    /// Prints the job's audit timeline newest first: one page of ILedger.ListEventsAsync scoped to the
    /// resolved job id, headed and continued by the job's public ref. This is the operator path to the
    /// "why" behind a status: the job snapshot carries only the message a Failed job failed with.
    /// </summary>
    private async Task<int> EventsAsync(JobLookup job, JobRef jobRef, int? take, string? cursor, bool json, CancellationToken ct)
    {
        var page = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, PageSize: take, Cursor: cursor), ct);

        // An empty page is a job with no retained events; a purged job reads the same way. Only the
        // second is an error, so an empty page is worth one existence probe before it is reported.
        if (page.Items.Count == 0 && !await StillExistsAsync(job, ct))
        {
            return await NotFoundAsync();
        }

        CliOutput.WriteEvents(output, jobRef, page, json);
        return ExitOk;
    }

    /// <summary>
    /// Runs an existing job in this process for debugging: starts the owning worker on the deployed catalog, whatever
    /// build this is, gives an Idle permanent job a manual firing and resets any other non-Ready job via restart
    /// semantics (a laned job restarted Blocked is reported, not run), then claims exactly that id and dispatches through
    /// the normal runner pipeline: the worker's claim loop never starts. Transient SKIP LOCKED / READPAST skips retry
    /// briefly while the row stays Ready and due; a live worker taking the row surfaces as not claimable.
    /// </summary>
    private async Task<int> DebugAsync(GetJobResponse snapshot, bool json, bool breakAtHandler, string actor, CancellationToken ct)
    {
        var jobId = snapshot.JobId;
        var jobRef = snapshot.JobRef;

        if (snapshot.Status is JobStatus.Executing)
        {
            await error.WriteLineAsync($"job {jobRef} is currently {snapshot.Status.Code}; cannot run it here.");
            return ExitRejected;
        }

        var runtime = runtimes.FirstOrDefault(r => string.Equals(r.WorkerNamespaceName, snapshot.JobNamespace, StringComparison.Ordinal));
        if (runtime is null)
        {
            await error.WriteLineAsync($"no worker for namespace '{snapshot.JobNamespace}' is registered in this process.");
            return ExitRejected;
        }

        await runtime.InitializeAsync(ct, debug: true);

        try
        {
            var madeReady = false;
            // A restart leaves a permanent job Idle, so an Idle one is fired instead, and only at the version debug read: a
            // job that a schedule or an operator fired meanwhile gets no second firing.
            var firing = snapshot.Status == JobStatus.Idle;
            if (snapshot.Status != JobStatus.Ready)
            {
                var job = JobLookup.ById(jobId);
                IJobControlResponse made = firing
                    ? await jobs.As(actor).RescheduleAsync(job, null, "cli debug", snapshot.Version, ct)
                    : await RestartAndNameFailedStepsAsync(job, () => jobs.As(actor).RestartAsync(job, "cli debug", ct: ct), ct);
                if (made.Action != ControlAction.Applied)
                {
                    var why = made.Action switch
                    {
                        ControlAction.VersionConflict => " It moved while debug started, and debug fires no job twice.",
                        ControlAction.Rejected when firing => " Its namespace is suspended or its definition is retired.",
                        ControlAction.Rejected => " Its status, lane, firing or schedule refuses a restart.",
                        _ => "",
                    };
                    var status = made.Status is { } s ? s.Code : "(none)";
                    await error.WriteLineAsync($"could not make job {jobRef} ready: {CliOutput.Code(made.Action)} (status {status}).{why}");
                    return ExitRejected;
                }

                // A laned job restarted behind a running member waits for its lane, so debug reports that and stops.
                if (made.Status == JobStatus.Blocked)
                {
                    if (json)
                    {
                        CliOutput.WriteControl(output, "debug", jobRef, made, json);
                    }
                    else
                    {
                        output.WriteLine($"job {jobRef} is blocked behind its lane's head; it runs once the lane moves on.");
                    }
                    return ExitOk;
                }
                madeReady = true;
            }

            // --break: raise the debugger and stop at the handler seam (see HandlerInvocation). Off Windows
            // there is no JIT attach dialog, so hint that a debugger must be attached manually.
            DebugBreak.Requested = breakAtHandler;
            if (breakAtHandler && !OperatingSystem.IsWindows())
            {
                await error.WriteLineAsync(
                    "--break: no JIT attach dialog off Windows; attach a debugger now and it will break at the handler."
                );
            }

            var outcome = await ClaimAndRunDebugAsync(runtime, snapshot.JobNamespace, jobId, ct);

            if (outcome == RunOnceStatus.NothingClaimed)
            {
                var fired = firing ? " The manual firing debug made runs once, on the worker that takes it." : "";
                await error.WriteLineAsync(
                    $"job {jobRef} was not claimable (a worker may hold or have taken it, its row was transiently locked, or it is not due).{fired}"
                );
                return ExitRejected;
            }

            var baselineFailures = madeReady ? 0 : snapshot.FailureCount;
            var final = await jobs.GetAsync(JobLookup.ById(jobId), ct);
            var attemptFailed =
                outcome is RunOnceStatus.Failed or RunOnceStatus.Retrying || (final is not null && final.FailureCount > baselineFailures);

            // Another worker may have run debug's firing and a schedule fired the job again before this claim: the run was
            // debug's own firing when it is the first execution since. A claim that a rate or a key turned away ran no handler.
            var manualFiring = firing && outcome != RunOnceStatus.Bounced && final?.ExecutionNumber == snapshot.ExecutionNumber + 1;
            CliOutput.WriteDebugRun(output, jobRef, outcome.ToString(), final?.Status, json, manualFiring);
            return attemptFailed ? ExitRejected : ExitOk;
        }
        finally
        {
            DebugBreak.Requested = false;
            await runtime.StopAsync(CancellationToken.None);
        }
    }

    private async Task<RunOnceStatus> ClaimAndRunDebugAsync(WorkerRuntime runtime, string jobNamespace, long jobId, CancellationToken ct)
    {
        Stopwatch? elapsed = null;
        while (true)
        {
            var outcome = await RunOnceWithHeartbeatAsync(runtime, jobNamespace, jobId, ct);
            if (outcome != RunOnceStatus.NothingClaimed)
            {
                return outcome;
            }

            if ((elapsed is not null && elapsed.Elapsed >= DebugClaimRetryBudget) || !await StillClaimableAsync(jobId, ct))
            {
                return outcome;
            }

            elapsed ??= Stopwatch.StartNew();
            await Task.Delay(DebugClaimRetryDelay, ct);
        }
    }

    private async Task<RunOnceStatus> RunOnceWithHeartbeatAsync(
        WorkerRuntime runtime,
        string jobNamespace,
        long jobId,
        CancellationToken ct
    )
    {
        // A debugger paused at a breakpoint easily outlives the lease TTL; pump the worker
        // heartbeat so the in-flight lease keeps extending while the handler is stopped.
        var runTask = runtime.RunOnceAsync(jobNamespace, jobId, ct);
        var runAwaited = false;
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                var finished = await Task.WhenAny(runTask, Task.Delay(HeartbeatPumpInterval, delayCts.Token));
                if (finished == runTask)
                {
                    await delayCts.CancelAsync();
                    runAwaited = true;
                    return await runTask;
                }

                ct.ThrowIfCancellationRequested();
                try
                {
                    await runtime.RunHeartbeatOnceAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Lease extension is best effort here; a missed tick only risks a steal, but the
                    // operator watching this run should still see that a tick failed.
                    await error.WriteLineAsync($"debug: heartbeat pump tick failed ({ex.Message}); lease may lapse.");
                }
            }
        }
        finally
        {
            if (!runAwaited)
            {
                _ = runTask.ContinueWith(
                    static late => _ = late.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
        }
    }

    private async ValueTask<bool> StillClaimableAsync(long jobId, CancellationToken ct)
    {
        var current = await jobs.GetAsync(JobLookup.ById(jobId), ct);
        if (current is null || current.Status != JobStatus.Ready)
        {
            return false;
        }

        if (current.NextRunAtUtc is not { } due)
        {
            return true;
        }

        var now = clock is not null ? await clock.GetUtcNowAsync(ct) : DateTime.UtcNow;
        return due <= now.AddSeconds(1);
    }
}
