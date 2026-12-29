namespace Acta;

/// <summary>
/// The CLI verbs. Read verbs and control verbs take a job ref, an idempotency key, or a permanent job's
/// &lt;ns&gt;/&lt;job&gt; as their target, and a read verb also an id:&lt;n&gt;; Debug runs an existing job in this process;
/// Enqueue takes a definition's &lt;ns&gt;/&lt;job&gt;; Deploy writes this build's definitions and schedules; Migrate applies the schema and then deploys; neither takes a
/// target; Help prints usage.
/// </summary>
internal enum CliVerb : byte
{
    Help = 0,
    Info = 1,
    Status = 2,
    Result = 3,
    Cancel = 4,
    Pause = 5,
    Resume = 6,
    Restart = 7,
    Signal = 8,
    Debug = 9,
    Events = 10,
    Explain = 11,
    Migrate = 12,
    Deploy = 13,
    ClearSignal = 14,
    ScheduleList = 15,
    ScheduleGet = 16,
    ScheduleUpsert = 17,
    ScheduleRemove = 18,
    ScheduleTrigger = 19,
    Input = 20,
    Enqueue = 21,
    SchedulePreview = 22,
    SequenceList = 23,
    SequenceGet = 24,
    SequenceEnsure = 25,
}
