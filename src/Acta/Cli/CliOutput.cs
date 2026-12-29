using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Acta;

/// <summary>
/// CLI result writers: plain key-value lines for humans, hand-written JSON for scripting. JSON is
/// emitted via Utf8JsonWriter so the core stays reflection-free for native AOT. Both spell a code in
/// its lowercase wire form and an instant in its round-trip form with no trailing zero digits, as the API does.
/// </summary>
internal static partial class CliOutput
{
    /// <summary>A control's action in its wire form, such as <c>already-in-state</c>.</summary>
    internal static string Code(ControlAction action) => JsonNamingPolicy.KebabCaseLower.ConvertName(action.ToString());

    /// <summary>An instant as the API's serializer writes it, such as <c>2026-11-08T04:47:22.164Z</c>.</summary>
    private static string Instant(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture);

    public static void WriteControl(TextWriter writer, string verb, JobRef jobRef, IJobControlResponse result, bool json)
    {
        // The signal verbs say why they were refused.
        var reason = result switch
        {
            RaiseJobSignalResponse raise => raise.Reason,
            ClearJobSignalResponse clear => clear.Reason,
            _ => null,
        };
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("verb", verb);
                w.WriteString("jobRef", jobRef.ToString());
                w.WriteString("action", Code(result.Action));
                WriteJsonStringOrNull(w, "status", result.Status?.Code);
                if (reason is not null)
                {
                    w.WriteString("reason", reason);
                }
            });
            return;
        }

        writer.WriteLine($"job: {jobRef}");
        writer.WriteLine($"action: {Code(result.Action)}");
        writer.WriteLine($"status: {(result.Status is { } s ? s.Code : "(none)")}");
        if (reason is not null)
        {
            writer.WriteLine($"reason: {reason}");
        }
    }

    public static void WriteSnapshot(TextWriter writer, GetJobResponse snapshot, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", snapshot.JobRef.ToString());
                w.WriteString("jobNamespace", snapshot.JobNamespace);
                w.WriteString("jobName", snapshot.JobName);
                WriteJsonStringOrNull(w, "tenantName", snapshot.TenantName);
                WriteJsonStringOrNull(w, "idempotencyKey", snapshot.IdempotencyKey);
                w.WriteString("status", snapshot.Status.Code);
                w.WriteString("createdAtUtc", snapshot.CreatedAtUtc);
                w.WriteNumber("failureCount", snapshot.FailureCount);
            });
            return;
        }

        writer.WriteLine($"job: {snapshot.JobRef}");
        writer.WriteLine($"namespace: {snapshot.JobNamespace}");
        writer.WriteLine($"name: {snapshot.JobName}");
        writer.WriteLine($"tenant: {snapshot.TenantName ?? "(none)"}");
        writer.WriteLine($"idempotency-key: {snapshot.IdempotencyKey ?? "(none)"}");
        writer.WriteLine($"status: {snapshot.Status.Code}");
        writer.WriteLine($"created-utc: {Instant(snapshot.CreatedAtUtc)}");
        writer.WriteLine($"failure-count: {snapshot.FailureCount}");

        // The snapshot reports state, not why. On a failed or cancelled job, point the operator at
        // the event timeline, which still carries the reason code and message.
        if (snapshot.Status is JobStatus.Failed or JobStatus.Cancelled)
        {
            writer.WriteLine($"explain: run 'jobs explain {snapshot.JobRef}' for a plain-English account and next action");
            writer.WriteLine($"events: run 'jobs events {snapshot.JobRef}' for the timeline and failure reason");
        }
    }

    /// <summary>
    /// Writes a job explanation. Plain output is flowing prose: an identity line, the one-sentence
    /// headline, a line per step, the recovery expectation when a lease has lapsed, and a trailing
    /// "Next action" line. JSON emits the structured <see cref="ExplainJobResponse"/> for tooling and the
    /// dashboard.
    /// </summary>
    public static void WriteExplanation(TextWriter writer, ExplainJobResponse x, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", x.JobRef.ToString());
                w.WriteString("jobNamespace", x.JobNamespace);
                w.WriteString("jobName", x.JobName);
                w.WriteString("status", x.Status.Code);
                w.WriteString("statusMeaning", x.StatusMeaning);
                w.WriteString("headline", x.Headline);

                if (x.ActiveWait is { } wait)
                {
                    w.WriteStartObject("activeWait");
                    w.WriteString("kind", wait.Kind.Code);
                    w.WriteString("name", wait.Name);
                    WriteJsonInstantOrNull(w, "dueAtUtc", wait.DueAtUtc);
                    if (wait.ChildJobRef is { } child)
                    {
                        w.WriteString("childJobRef", child.ToString());
                    }
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteNull("activeWait");
                }

                if (x.Lease is { } lease)
                {
                    w.WriteStartObject("lease");
                    WriteJsonStringOrNull(w, "workerRef", lease.WorkerRef?.ToString());
                    WriteJsonStringOrNull(w, "workerVersion", lease.WorkerVersion);
                    WriteJsonInstantOrNull(w, "expiresAtUtc", lease.ExpiresAtUtc);
                    w.WriteBoolean("expired", lease.Expired);
                    WriteJsonInstantOrNull(w, "workerLastSeenAtUtc", lease.WorkerLastSeenAtUtc);
                    w.WriteBoolean("workerDead", lease.WorkerDead);
                    w.WriteString("recoveryExpectation", lease.RecoveryExpectation);
                    w.WriteEndObject();
                }
                else
                {
                    w.WriteNull("lease");
                }

                WriteArray(w, "steps", x.Steps, s =>
                {
                    w.WriteString("name", s.Name);
                    w.WriteString("status", s.Status.Code);
                    w.WriteString("explanation", s.Explanation);
                });
                w.WriteBoolean("stepsHasMore", x.StepsHasMore);

                WriteJsonStringOrNull(w, "lastExecutedBy", x.LastExecutedBy);
                WriteJsonStringOrNull(w, "reason", x.Reason);

                WriteArray(w, "nextActions", x.NextActions, a =>
                {
                    w.WriteString("kind", a.Kind);
                    w.WriteString("description", a.Description);
                });
            });
            return;
        }

        writer.WriteLine($"{x.JobRef}  {x.JobNamespace}/{x.JobName}");
        writer.WriteLine(x.Headline);

        if (x.Reason is { } reason)
        {
            writer.WriteLine();
            writer.WriteLine("Reason:");
            writer.WriteLine($"- {reason}");
        }

        if (x.Lease is { Expired: true } expiredLease)
        {
            writer.WriteLine();
            writer.WriteLine("Worker:");
            writer.WriteLine($"- {LeaseWorkerLabel(expiredLease)}.");
            if (expiredLease.WorkerLastSeenAtUtc is { } seen)
            {
                writer.WriteLine($"- Last heartbeat at {Instant(seen)}.");
            }
            if (expiredLease.WorkerDead)
            {
                writer.WriteLine("- Worker is marked Dead.");
            }
            writer.WriteLine($"- {Sentence(expiredLease.RecoveryExpectation)}");
        }

        if (x.Lease is null && x.LastExecutedBy is { } lastWorker)
        {
            writer.WriteLine();
            writer.WriteLine("Last activity:");
            writer.WriteLine($"- Last executed on worker {lastWorker}.");
        }

        if (x.Steps.Count > 0 || x.ActiveWait?.Kind == CheckpointKind.Timer)
        {
            writer.WriteLine();
            writer.WriteLine("Durable work:");
            foreach (var s in x.Steps)
            {
                writer.WriteLine($"- Step \"{s.Name}\" {s.Explanation}.");
            }
            if (x.StepsHasMore)
            {
                writer.WriteLine("- Older steps are not shown.");
            }
            if (x.ActiveWait?.Kind == CheckpointKind.Timer && x.Lease is null)
            {
                writer.WriteLine("- The job holds no executor while waiting.");
            }
        }

        if (x.NextActions.Count > 0)
        {
            writer.WriteLine();
            writer.WriteLine(x.NextActions.Count == 1 ? "Next action:" : "Next actions:");
            foreach (var action in x.NextActions)
            {
                writer.WriteLine($"- {Sentence(action.Description)}");
            }
        }
    }

    /// <summary>
    /// Same identity rule the explanation prose uses: the ref, with the deployment version beside it when one is
    /// recorded, else a non-identity phrase once the holder's row has been purged.
    /// </summary>
    private static string LeaseWorkerLabel(ExplainJobLease lease)
    {
        var worker = lease.WorkerRef switch
        {
            { } workerRef when lease.WorkerVersion is { Length: > 0 } version => $"Worker {workerRef} (version {version})",
            { } workerRef => $"Worker {workerRef}",
            null => "Worker is no longer registered",
        };
        return lease.ExpiresAtUtc is { } expires ? $"{worker}, lease expired at {Instant(expires)}" : worker;
    }

    private static string Sentence(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var text = char.ToUpperInvariant(value[0]) + value[1..];
        return text[^1] is '.' or '!' or '?' ? text : text + ".";
    }

    private static void WriteJsonInstantOrNull(Utf8JsonWriter w, string name, DateTime? value)
    {
        if (value is { } v)
        {
            w.WriteString(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    /// <summary>
    /// Writes a page of audit events newest first in plain or JSON format. Each event prints its
    /// instant, code, worker, and attempt on one line; its message, actor, and details, when present,
    /// follow on indented lines. A trailing hint surfaces the cursor for the next page.
    /// </summary>
    public static void WriteEvents(TextWriter writer, JobRef jobRef, IPagedResponse<ListEventsItem> page, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", jobRef.ToString());
                WriteArray(w, "events", page.Items, e =>
                {
                    w.WriteString("createdAtUtc", e.CreatedAtUtc);
                    w.WriteString("eventCode", e.EventCode.Code);
                    WriteJsonStringOrNull(w, "message", e.Message);
                    WriteJsonStringOrNull(w, "actor", e.Actor);
                    WriteJsonStringOrNull(w, "detailsText", e.DetailsText);
                    if (e.WorkerRef is { } workerRef)
                    {
                        w.WriteString("workerRef", workerRef.ToString());
                    }
                    if (e.ExecutionNumber is { } en)
                    {
                        w.WriteNumber("executionNumber", en);
                    }
                });
                WriteJsonStringOrNull(w, "nextCursor", page.HasMore ? page.NextCursor : null);
            });
            return;
        }

        writer.WriteLine($"Events for job {jobRef} (newest first)");
        writer.WriteLine();
        if (page.Items.Count == 0)
        {
            writer.WriteLine("(no events)");
            return;
        }

        foreach (var e in page.Items)
        {
            var attempt = e.WorkerRef is { } worker ? $"  worker {worker}" : "";
            attempt += e.ExecutionNumber is { } en ? $"  exec {en}" : "";
            writer.WriteLine($"{Instant(e.CreatedAtUtc)}  {e.EventCode.Code}{attempt}");
            if (e.Message is { } message)
            {
                writer.WriteLine($"  message: {message}");
            }
            if (e.Actor is { } actor)
            {
                writer.WriteLine($"  actor: {actor}");
            }
            if (e.DetailsText is { } details)
            {
                writer.WriteLine($"  details: {details}");
            }
        }

        if (page.HasMore && page.NextCursor is { } cursor)
        {
            writer.WriteLine();
            writer.WriteLine($"more events available; next page: jobs events {jobRef} --after {cursor}");
        }
    }

    private static void WriteJsonStringOrNull(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    private static void WriteArray<T>(Utf8JsonWriter w, string name, IEnumerable<T> items, Action<T> writeMembers)
    {
        w.WriteStartArray(name);
        foreach (var item in items)
        {
            w.WriteStartObject();
            writeMembers(item);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>
    /// Writes a debug-run verdict: the targeted job, the single-run outcome, the job's status after the run (null when
    /// the row is gone), and that the firing was manual when debug made it, since its handler then saw no schedule.
    /// </summary>
    public static void WriteDebugRun(TextWriter writer, JobRef jobRef, string run, JobStatus? status, bool json, bool manualFiring = false)
    {
        var runCode = JsonNamingPolicy.KebabCaseLower.ConvertName(run);
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", jobRef.ToString());
                w.WriteString("run", runCode);
                WriteJsonStringOrNull(w, "status", status?.Code);
                if (manualFiring)
                {
                    w.WriteString("firing", "manual");
                }
            });
            return;
        }

        writer.WriteLine($"job: {jobRef}");
        writer.WriteLine($"run: {runCode}");
        writer.WriteLine($"status: {(status is { } p ? p.Code : "(none)")}");
        if (manualFiring)
        {
            writer.WriteLine("firing: manual, so ctx.TriggeringSchedules was empty");
        }
    }

    public static void WriteStatus(TextWriter writer, JobRef jobRef, JobStatus status, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", jobRef.ToString());
                w.WriteString("status", status.Code);
            });
            return;
        }

        writer.WriteLine($"job: {jobRef}");
        writer.WriteLine($"status: {status.Code}");
    }

    /// <summary>Writes what an enqueue answered, as the API does: the job, new or the one that already had the key, and which it was.</summary>
    public static void WriteEnqueue(TextWriter writer, EnqueueJobResponse enqueued, bool json)
    {
        var action = JsonNamingPolicy.KebabCaseLower.ConvertName(enqueued.Action.ToString());
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", enqueued.JobRef.ToString());
                w.WriteString("action", action);
            });
            return;
        }

        writer.WriteLine($"job: {enqueued.JobRef}");
        writer.WriteLine($"action: {action}");
    }

    public static void WriteUsage(TextWriter writer, IReadOnlyList<string> namespaces)
    {
        writer.WriteLine("Usage: <app> jobs <verb> <job> [options]");
        writer.WriteLine("       <app> jobs schedule <list|get|upsert|remove|trigger|preview> [args] [options]");
        writer.WriteLine("       <app> jobs sequence <list|get|ensure> [args] [options]");
        writer.WriteLine("       <app> jobs enqueue <ns>/<job> [--input <json>] --key <key> [--tenant <tenant>] [--json]");
        writer.WriteLine("       <app> jobs migrate [--force] [--json]");
        writer.WriteLine("       <app> jobs deploy [--dry-run] [--force] [--json]");
        writer.WriteLine();
        writer.WriteLine("Verbs:");
        writer.WriteLine("  info     <job-ref|idempotency-key|id:n>          print the job row");
        writer.WriteLine("  status   <job-ref|idempotency-key|id:n>          print the current status");
        writer.WriteLine("  input    <job-ref|idempotency-key|id:n>          print the stored input payload");
        writer.WriteLine("  result   <job-ref|idempotency-key|id:n>          print the latest result payload");
        writer.WriteLine("  cancel   <job-ref|idempotency-key>               cancel the job (cascades to children)");
        writer.WriteLine("  pause    <job-ref|idempotency-key>               pause a job before it runs");
        writer.WriteLine(
            "  resume   <job-ref|idempotency-key>               resume a paused job at its next run time, or now if past or suspended"
        );
        writer.WriteLine(
            "  restart  <job-ref|idempotency-key>               reset a non-executing job to ready; a permanent job stays idle until its next firing (see schedule trigger)"
        );
        writer.WriteLine("  signal   <job-ref|idempotency-key> <name>        raise a signal (add --value for a payload)");
        writer.WriteLine("  clear-signal <job-ref|idempotency-key> <name>    clear a finished job's signal before a restart");
        writer.WriteLine(
            "  debug    <job-ref|idempotency-key>               run only this one job in-process (this worker runs nothing else)"
        );
        writer.WriteLine("  events   <job-ref|idempotency-key|id:n>          print the job's audit timeline newest first");
        writer.WriteLine("  explain  <job-ref|idempotency-key|id:n>          explain the job's state in plain English + next action");
        writer.WriteLine("  enqueue  <ns>/<job> --key <key>                  enqueue a job, once its input reads as the job's input type");
        writer.WriteLine("  schedule list [--ns] [--job] [--origin] [--tenant] [--all] list recurring schedules");
        writer.WriteLine("  schedule get <ns>/<job>/<name>                   print one schedule's details, origin, tenant, and input");
        writer.WriteLine("  schedule upsert <ns>/<job>/<name> --expression|--calendar  create or update a runtime dynamic schedule");
        writer.WriteLine("  schedule remove <ns>/<job>/<name> [--reason]     hard-delete a runtime dynamic schedule");
        writer.WriteLine("  schedule trigger <ns>/<job>/<name> [--reason]    fire the schedule once now and print the ref of its job");
        writer.WriteLine(
            "  schedule preview <ns>/<job>/<name> [--from] [--count]  print the schedule's coming firings, in its zone and in UTC"
        );
        writer.WriteLine("  sequence list [--prefix]                         list sequences and the number each stands at");
        writer.WriteLine("  sequence get <name>                              print the number a sequence stands at");
        writer.WriteLine("  sequence ensure <name> --at-least <n>            bring a sequence to at least a number; never lowers it");
        writer.WriteLine("  migrate                                          apply the Acta migrations this database lacks, then deploy");
        writer.WriteLine("  deploy                                           write this build's job definitions and schedules, then exit");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --reason <msg>   reason message for cancel/pause/resume/restart and schedule upsert/remove/trigger");
        writer.WriteLine("  --value <json>   JSON payload for signal (omit for a presence-only signal)");
        writer.WriteLine("  --input <json>   enqueue: the job's input, stored as given");
        writer.WriteLine("  --key <key>      enqueue: the idempotency key; a key a job already has answers that job and enqueues nothing");
        writer.WriteLine("  --tenant <name>  enqueue: the tenant the job is about");
        writer.WriteLine("  --actor <name>   actor a control records on its event (default: the operating system's user name)");
        writer.WriteLine("  --take <n>       events, schedule list, sequence list: page size (default 50, max 100)");
        writer.WriteLine("  --after <cursor> events, schedule list, sequence list: continuation cursor from a previous page");
        writer.WriteLine("  --from <instant> schedule preview: print the firings after this ISO-8601 instant (default: now)");
        writer.WriteLine("  --count <n>      schedule preview: how many firings to print (default 10, max 50)");
        writer.WriteLine("  --prefix <text>  sequence list: only the sequences whose names start with this");
        writer.WriteLine("  --at-least <n>   sequence ensure: the number to bring the sequence to, 0 or more");
        writer.WriteLine("  --ns <ns>        read the target as an idempotency key in this namespace alone");
        writer.WriteLine("  --break          debug: raise the debugger and stop at the job's handler entry");
        writer.WriteLine("  --dry-run        deploy: run the deploy and roll it back, writing nothing; exits as the deploy would");
        writer.WriteLine(
            "  --force          deploy/migrate: deploy a build that deployed earlier and is no longer current, or contract drift that ContractDriftMode Fail refuses"
        );
        writer.WriteLine("  --json           print the result as JSON");
        writer.WriteLine();
        writer.WriteLine("A job_... target is a job ref or its address, id:<n> the internal job id (reads only),");
        writer.WriteLine("and any other target, a bare integer included, an idempotency key in any registered namespace.");
        writer.WriteLine("A <ns>/<job> target names that job's permanent job too; a target that names several jobs is refused.");
        writer.WriteLine();
        writer.WriteLine($"Registered namespaces: {(namespaces.Count == 0 ? "(none)" : string.Join(", ", namespaces))}");
        writer.WriteLine("Exit codes: 0 applied/found, 1 rejected/failed, 2 not found, 64 usage error, 130 cancelled (Ctrl-C).");
    }

    /// <summary>
    /// The UTF-8 JSON bytes are decoded to a string and re-encoded by the TextWriter; the CLI host
    /// sets Console.OutputEncoding to UTF-8 so non-ASCII reason messages survive the round trip. The
    /// output goes to a terminal or a script, never into a page, so it escapes only what JSON requires.
    /// </summary>
    private static void WriteJson(TextWriter writer, Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            body(json);
            json.WriteEndObject();
        }
        writer.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }
}
