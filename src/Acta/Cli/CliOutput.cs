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
internal static class CliOutput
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
                if (result.Status is { } status)
                {
                    w.WriteString("status", status.Code);
                }
                else
                {
                    w.WriteNull("status");
                }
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
                if (snapshot.IdempotencyKey is { } key)
                {
                    w.WriteString("idempotencyKey", key);
                }
                else
                {
                    w.WriteNull("idempotencyKey");
                }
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
        if (snapshot.Status is JobStatusCode.Failed or JobStatusCode.Cancelled)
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

                w.WriteStartArray("steps");
                foreach (var s in x.Steps)
                {
                    w.WriteStartObject();
                    w.WriteString("name", s.Name);
                    w.WriteString("status", s.Status.Code);
                    w.WriteString("explanation", s.Explanation);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteBoolean("stepsHasMore", x.StepsHasMore);

                WriteJsonStringOrNull(w, "lastExecutedBy", x.LastExecutedBy);
                WriteJsonStringOrNull(w, "reason", x.Reason);

                w.WriteStartArray("nextActions");
                foreach (var a in x.NextActions)
                {
                    w.WriteStartObject();
                    w.WriteString("kind", a.Kind);
                    w.WriteString("description", a.Description);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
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

        if (x.Steps.Count > 0 || x.ActiveWait?.Kind == CheckpointKindCode.Timer)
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
            if (x.ActiveWait?.Kind == CheckpointKindCode.Timer && x.Lease is null)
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
                w.WriteStartArray("events");
                foreach (var e in page.Items)
                {
                    w.WriteStartObject();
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
                    w.WriteEndObject();
                }
                w.WriteEndArray();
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

    /// <summary>
    /// Writes a debug-run verdict: the targeted job, the single-run outcome, and the job's
    /// status after the run (null when the row is gone).
    /// </summary>
    public static void WriteDebugRun(TextWriter writer, JobRef jobRef, string run, JobStatusCode? status, bool json)
    {
        var runCode = JsonNamingPolicy.KebabCaseLower.ConvertName(run);
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("jobRef", jobRef.ToString());
                w.WriteString("run", runCode);
                if (status is { } s)
                {
                    w.WriteString("status", s.Code);
                }
                else
                {
                    w.WriteNull("status");
                }
            });
            return;
        }

        writer.WriteLine($"job: {jobRef}");
        writer.WriteLine($"run: {runCode}");
        writer.WriteLine($"status: {(status is { } p ? p.Code : "(none)")}");
    }

    /// <summary>
    /// The migrations one schema took, in apply order (none means it was already up to date), then what the deploy
    /// that follows them did in each namespace.
    /// </summary>
    public static void WriteMigrate(
        TextWriter writer,
        string schema,
        IReadOnlyList<string> applied,
        IReadOnlyList<NamespaceDeployment> deployments,
        bool json
    )
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("schema", schema);
                w.WriteStartArray("applied");
                foreach (var name in applied)
                {
                    w.WriteStringValue(name);
                }
                w.WriteEndArray();
                WriteDeployments(w, deployments);
            });
            return;
        }

        if (applied.Count == 0)
        {
            writer.WriteLine($"schema {schema} is up to date");
        }

        foreach (var name in applied)
        {
            writer.WriteLine($"applied {name} to schema {schema}");
        }

        WriteDeployments(writer, deployments);
        if (deployments.Any(d => d.Refused))
        {
            writer.WriteLine("the deploy was refused, so no definition was written; the schema stays applied");
            writer.WriteLine("use --force to deploy it");
        }
    }

    /// <summary>What a deploy did, or what a dry run would have done, in each namespace the host runs a worker for.</summary>
    public static void WriteDeploy(TextWriter writer, IReadOnlyList<NamespaceDeployment> deployments, bool dryRun, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteBoolean("dryRun", dryRun);
                WriteDeployments(w, deployments);
            });
            return;
        }

        if (deployments.Count == 0)
        {
            writer.WriteLine("no worker namespace is registered in this host; nothing to deploy");
        }

        WriteDeployments(writer, deployments);
        var refused = deployments.Any(d => d.Refused);
        if (dryRun)
        {
            writer.WriteLine(refused ? "dry run: nothing was written; the deploy would be refused" : "dry run: nothing was written");
        }
        else if (refused)
        {
            writer.WriteLine("the deploy was refused, so nothing was written");
        }
        if (refused)
        {
            writer.WriteLine("use --force to deploy it");
        }
    }

    private static void WriteDeployments(TextWriter writer, IReadOnlyList<NamespaceDeployment> deployments)
    {
        foreach (var d in deployments)
        {
            if (d.IsOlder)
            {
                writer.WriteLine($"namespace {d.NamespaceName}: deployed at {d.CurrentDeploymentVersion}");
                writer.WriteLine($"  this build ({d.DeploymentVersion}) deployed earlier; nothing changed");
                writer.WriteLine("  use --force to deploy it");
                continue;
            }

            var environment = d.EnvironmentName is { Length: > 0 } name ? $" ({name})" : "";
            writer.WriteLine($"namespace {d.NamespaceName}: {d.DeploymentVersion}{environment}");
            foreach (var job in d.Added)
            {
                writer.WriteLine($"  added    {job}");
            }
            foreach (var job in d.Changed)
            {
                writer.WriteLine($"  changed  {job}");
                WriteDrift(writer, job, d);
            }
            writer.WriteLine($"  {d.Unchanged} {(d.Unchanged == 1 ? "job" : "jobs")} unchanged");
            if (d.Undeclared.Count > 0)
            {
                writer.WriteLine($"  not declared by this build: {string.Join(", ", d.Undeclared)}");
            }
            if (d.Refused)
            {
                writer.WriteLine("  refused: contract drift under ContractDriftMode Fail");
            }
        }
    }

    /// <summary>The payload contract and the durable names the deploy changes in <paramref name="job"/>, and the kinds it could not check.</summary>
    private static void WriteDrift(TextWriter writer, string job, NamespaceDeployment d)
    {
        foreach (var drift in d.PayloadDrifts.Where(p => p.JobName == job))
        {
            writer.WriteLine($"    payload  {ContractDriftPolicy.Changes(drift.Stored, drift.Incoming)}");
        }

        if (d.NameDrifts.FirstOrDefault(n => n.JobName == job) is not { } names)
        {
            return;
        }

        foreach (var c in names.Changes)
        {
            writer.WriteLine(
                c.Change == DurableNameChange.Guard
                    ? $"    guard    {c.Kind} {c.Name}: {c.StoredGuard} -> {c.BuildGuard}"
                    : $"    {c.Change, -8} {c.Kind} {c.Name}"
            );
        }
        foreach (var kind in names.Unknown)
        {
            writer.WriteLine($"    unknown  {kind}: not every name was read, so compatibility is not established");
        }
    }

    private static void WriteDeployments(Utf8JsonWriter w, IReadOnlyList<NamespaceDeployment> deployments)
    {
        w.WriteBoolean("refused", deployments.Any(d => d.Refused));
        w.WriteStartArray("namespaces");
        foreach (var d in deployments)
        {
            w.WriteStartObject();
            w.WriteString("namespace", d.NamespaceName);
            w.WriteString("deploymentVersion", d.DeploymentVersion);
            WriteJsonStringOrNull(w, "environment", d.EnvironmentName);
            WriteJsonStringOrNull(w, "currentDeploymentVersion", d.CurrentDeploymentVersion);
            w.WriteBoolean("older", d.IsOlder);
            WriteNames(w, "added", d.Added);
            WriteNames(w, "changed", d.Changed);
            w.WriteNumber("unchanged", d.Unchanged);
            WriteNames(w, "undeclared", d.Undeclared);
            w.WriteBoolean("refused", d.Refused);
            w.WriteStartArray("payloadChanges");
            foreach (var drift in d.PayloadDrifts)
            {
                w.WriteStartObject();
                w.WriteString("job", drift.JobName);
                w.WriteString("change", ContractDriftPolicy.Changes(drift.Stored, drift.Incoming));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("nameChanges");
            foreach (var drift in d.NameDrifts)
            {
                foreach (var c in drift.Changes)
                {
                    w.WriteStartObject();
                    w.WriteString("job", drift.JobName);
                    w.WriteString("kind", c.Kind);
                    w.WriteString("name", c.Name);
                    w.WriteString("change", c.Change);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("unknown");
            foreach (var drift in d.NameDrifts.Where(n => n.Unknown.Count > 0))
            {
                w.WriteStartObject();
                w.WriteString("job", drift.JobName);
                WriteNames(w, "kinds", drift.Unknown);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        static void WriteNames(Utf8JsonWriter w, string name, IReadOnlyList<string> values)
        {
            w.WriteStartArray(name);
            foreach (var value in values)
            {
                w.WriteStringValue(value);
            }
            w.WriteEndArray();
        }
    }

    public static void WriteStatus(TextWriter writer, JobRef jobRef, JobStatusCode status, bool json)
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

    public static void WriteUsage(TextWriter writer, IReadOnlyList<string> namespaces)
    {
        writer.WriteLine("Usage: <app> jobs <verb> <job> [options]");
        writer.WriteLine("       <app> jobs migrate [--force] [--json]");
        writer.WriteLine("       <app> jobs deploy [--dry-run] [--force] [--json]");
        writer.WriteLine();
        writer.WriteLine("Verbs:");
        writer.WriteLine("  info     <job-ref|idempotency-key|id:n>          print the job row");
        writer.WriteLine("  status   <job-ref|idempotency-key|id:n>          print the current status");
        writer.WriteLine("  result   <job-ref|idempotency-key|id:n>          print the latest result payload");
        writer.WriteLine("  cancel   <job-ref|idempotency-key>               cancel the job (cascades to children)");
        writer.WriteLine("  pause    <job-ref|idempotency-key>               pause a job before it runs");
        writer.WriteLine(
            "  resume   <job-ref|idempotency-key>               resume a paused job at its next run time, or now if past or suspended"
        );
        writer.WriteLine("  restart  <job-ref|idempotency-key>               reset any non-executing job to ready");
        writer.WriteLine("  signal   <job-ref|idempotency-key> <name>        raise a signal (add --value for a payload)");
        writer.WriteLine("  clear-signal <job-ref|idempotency-key> <name>    clear a finished job's signal before a restart");
        writer.WriteLine(
            "  debug    <job-ref|idempotency-key>               run only this one job in-process (this worker runs nothing else)"
        );
        writer.WriteLine("  events   <job-ref|idempotency-key|id:n>          print the job's audit timeline newest first");
        writer.WriteLine("  explain  <job-ref|idempotency-key|id:n>          explain the job's state in plain English + next action");
        writer.WriteLine("  migrate                                          apply the Acta migrations this database lacks, then deploy");
        writer.WriteLine("  deploy                                           write this build's job definitions and schedules, then exit");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --reason <msg>   reason message for cancel/pause/resume/restart");
        writer.WriteLine("  --value <json>   JSON payload for signal (omit for a presence-only signal)");
        writer.WriteLine("  --actor <name>   actor a control records on its event (default: the operating system's user name)");
        writer.WriteLine("  --take <n>       events page size (default 50, max 100)");
        writer.WriteLine("  --after <cursor> events continuation cursor from a previous page");
        writer.WriteLine("  --ns <ns>        namespace for idempotency-key lookups (required with several registered)");
        writer.WriteLine("  --break          debug: raise the debugger and stop at the job's handler entry");
        writer.WriteLine("  --dry-run        deploy: run the deploy and roll it back, writing nothing; exits as the deploy would");
        writer.WriteLine(
            "  --force          deploy/migrate: deploy a build that deployed earlier and is no longer current, or contract drift that ContractDriftMode Fail refuses"
        );
        writer.WriteLine("  --json           print the result as JSON");
        writer.WriteLine();
        writer.WriteLine("A job_... target is a job ref, id:<n> the internal job id from a log line (reads only),");
        writer.WriteLine("and any other target, a bare integer included, an idempotency key (see --ns).");
        writer.WriteLine("Omit a read's target to take it from the clipboard; a control always names its job.");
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
