# How to list and page through jobs

## Remember

- Lists page by cursor: pass a page's `NextCursor` back until `HasMore` is false. A cursor belongs to its query, and a stale one is rejected.
- The names in `[Job("generate-report")]` and `[Job("send-notification")]`, and the namespace in `[assembly: JobNamespace("operator-queries")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GenerateReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `generate-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).
