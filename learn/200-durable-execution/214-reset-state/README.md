# How to start each firing of a recurring job clean

## Remember

- Most recurring jobs need no reset: a permanent job puts the firing or the period in a step's name and keeps its variables. A reset clears every step, variable and signal of the job at once, so call it only where the job must drop them all, as this monitor does, and not unless you know what it takes away.
- A value written after the reset is lost when the process dies between the two, so a job that resets keeps what it must carry in a row of its own.
- `"reading-count"` is the key to the stored count. A renamed variable reads as absent.
- The name in `[Job("collect-metrics")]` and the namespace in `[assembly: JobNamespace("reset-state")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
