# How to chain jobs into a pipeline

## Remember

- The jobs of the chain are independent jobs, not a parent and its children: each hands over to the next and ends, and each is stored under its own job name. The names in `[Job("ingest-document")]`, `[Job("render-pdf")]` and `[Job("archive-file")]`, and the namespace in `[assembly: JobNamespace("chained-jobs")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `IngestDocument` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `ingest-document-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).
