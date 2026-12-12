using System.Diagnostics;

namespace Acta;

/// <summary>
/// The spans a job leaves on the <c>Acta</c> activity source: one for its enqueue, one for each attempt whose handler
/// runs, and one for each step whose body runs. Nothing is made, and no traceparent stored, until a listener asks for
/// the source, and a system job leaves no attempt or step span. Span names and attributes are the operator-facing
/// trace surface, pinned by <c>JobTraceSpec</c>; every attribute a span has at its start is given at creation, where a
/// sampler reads it.
/// </summary>
internal static class JobTrace
{
    public const string SourceName = "Acta";

    public const string JobRefTag = "acta.job.ref";
    public const string OutcomeTag = "acta.outcome";

    private const string JobNameTag = "acta.job.name";
    private const string JobCountTag = "acta.job.count";
    private const string NamespaceTag = "acta.namespace";
    private const string LedgerTag = "acta.ledger";
    private const string ExecutionNumberTag = "acta.execution.number";
    private const string StepNameTag = "acta.step.name";

    private static readonly ActivitySource Source = new(SourceName);

    /// <summary>
    /// Starts the span of one enqueue and gives <paramref name="row"/> its traceparent as the correlation key when the
    /// row has none to store or inherit: a root, or a child its parent's own handler enqueues
    /// (<paramref name="byParent"/>), which passes the parent's key. The job's attempts are then children of this span,
    /// and so are those of every job that inherits the key. A call outside any trace that starts none has no span.
    /// </summary>
    public static Activity? StartEnqueue(ref JobEnqueueValues row, bool byParent, string? ledger)
    {
        var starts = StartsTrace(row, byParent);
        if (!Source.HasListeners() || (!starts && Activity.Current is null))
        {
            return null;
        }

        var span = Source.StartActivity(
            $"enqueue {row.JobName}",
            ActivityKind.Producer,
            default(ActivityContext),
            Tags(row.NamespaceName, row.JobName, ledger)
        );
        if (starts && Traceparent(span) is { } traceparent)
        {
            row = row with { CorrelationKey = traceparent };
        }

        return span;
    }

    /// <summary>
    /// <see cref="StartEnqueue(ref JobEnqueueValues, bool, string?)"/> for a batch: one span, named for the job when
    /// every row is the same job, whose traceparent every row that starts a trace stores.
    /// </summary>
    public static Activity? StartEnqueue(JobEnqueueValues[] rows, bool byParent, string? ledger)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var first = rows[0];
        var starts = false;
        var oneJob = true;
        foreach (var row in rows)
        {
            starts |= StartsTrace(row, byParent);
            oneJob &= row.JobName == first.JobName && row.NamespaceName == first.NamespaceName;
        }

        if (!starts && Activity.Current is null)
        {
            return null;
        }

        var tags = oneJob ? Tags(first.NamespaceName, first.JobName, ledger) : Tags(ledger);
        tags.Add(JobCountTag, rows.Length);
        var span = Source.StartActivity(
            oneJob ? $"enqueue {first.JobName}" : "enqueue",
            ActivityKind.Producer,
            default(ActivityContext),
            tags
        );
        if (starts && Traceparent(span) is { } traceparent)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (StartsTrace(rows[i], byParent))
                {
                    rows[i] = rows[i] with { CorrelationKey = traceparent };
                }
            }
        }

        return span;
    }

    /// <summary>
    /// The caller's traceparent, which a job staged in an outbox with no correlation key stores: the relay enqueues it
    /// later, outside the caller's trace. Null outside a trace.
    /// </summary>
    public static string? CallerTraceparent() => Source.HasListeners() ? Traceparent(span: null) : null;

    /// <summary>
    /// Starts the span of an attempt whose handler is about to run: a child of the span the job's correlation key names
    /// when the key is a traceparent, and otherwise the root of a trace of its own.
    /// </summary>
    public static Activity? StartExecute(ClaimedJob job, string jobNamespace, string jobName)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        // An attempt is never a child of the activity its worker happened to start under, which a span given no parent
        // would be; neither is what a system job's handler enqueues.
        Activity.Current = null;
        if (NameSyntax.StartsWithSystemPrefix(jobName))
        {
            return null;
        }

        ActivityContext.TryParse(job.CorrelationKey, null, isRemote: true, out var parent);
        var tags = Tags(jobNamespace, jobName, job.JobRef.Ledger);
        tags.Add(JobRefTag, job.JobRef.ToString());
        tags.Add(ExecutionNumberTag, job.ExecutionNumber);
        return Source.StartActivity($"execute {jobName}", ActivityKind.Consumer, parent, tags);
    }

    /// <summary>Starts the span of a step whose body is about to run, under the attempt's span or one the handler opened.</summary>
    public static Activity? StartStep(JobRef jobRef, string jobNamespace, string jobName, string stepName)
    {
        if (!Source.HasListeners() || NameSyntax.StartsWithSystemPrefix(jobName))
        {
            return null;
        }

        var tags = Tags(jobNamespace, jobName, jobRef.Ledger);
        tags.Add(JobRefTag, jobRef.ToString());
        tags.Add(StepNameTag, stepName);
        return Source.StartActivity($"step {stepName}", ActivityKind.Internal, default(ActivityContext), tags);
    }

    /// <summary>Marks a span failed: status Error, and <paramref name="exception"/> recorded on it when there is one.</summary>
    public static void Fail(Activity? span, Exception? exception, string? message = null)
    {
        if (span is null)
        {
            return;
        }

        span.SetStatus(ActivityStatusCode.Error, message ?? exception?.Message);
        if (exception is not null)
        {
            span.AddException(exception);
        }
    }

    private static bool StartsTrace(JobEnqueueValues row, bool byParent) =>
        row.CorrelationKey is null && (row.ParentJobId is null || byParent);

    /// <summary>
    /// The traceparent a job stores: the span's own, or the caller's when a sampler dropped the span, so the job's
    /// attempts follow the caller's sampling. Null for an id that is not a W3C traceparent.
    /// </summary>
    private static string? Traceparent(Activity? span) =>
        (span ?? Activity.Current) is { IdFormat: ActivityIdFormat.W3C } current ? current.Id : null;

    private static TagList Tags(string jobNamespace, string jobName, string? ledger)
    {
        var tags = Tags(ledger);
        tags.Add(NamespaceTag, jobNamespace);
        tags.Add(JobNameTag, jobName);
        return tags;
    }

    private static TagList Tags(string? ledger)
    {
        var tags = new TagList();
        if (ledger is not null)
        {
            tags.Add(LedgerTag, ledger);
        }

        return tags;
    }
}
