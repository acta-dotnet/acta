# How to read Acta's metrics

## Remember

- Acta publishes on one .NET meter, `Acta`. `AddMeter("Acta")` adds it to an OpenTelemetry pipeline, and the exporter the app already uses carries it from there.
- `acta.executions` counts finished executions and tags each with its `outcome`: succeeded, failed, rescheduled, slept, suspended, cancelled, or paused. A job that fails once and then succeeds counts twice, once under each.
- Every instrument but `acta.completions.unsettled` carries a `namespace` tag, and the ones that measure a job carry its `job_name` too, so one chart can be split by job.
- Each instrument declares its own unit: milliseconds for the timings, and seconds for the two lags that can run to hours, `acta.alerts.lag` and `acta.schedule.due.age`. The whole list is in [the operator guide](../../../docs/operator-guide.md#metrics).
- A listener that throws loses that one measurement and nothing else: the worker keeps running jobs.
- The name in `[Job("resize-image")]` and the namespace in `[assembly: JobNamespace("metrics")]` are stored with every job, and both appear as tag values. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ResizeImage` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `resize-image-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**Four jobs run. One of them fails on its first execution and succeeds on its second. What does `acta.executions` add up to?**

- 4: one for each job
- 5: one for each execution
- 1: only failures are counted

<details><summary>Answer</summary>

5: one for each execution. The counter counts executions, not jobs: four tagged `succeeded` and one tagged `failed`.

</details>
