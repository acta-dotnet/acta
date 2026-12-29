namespace Acta;

/// <summary>
/// One parsed CLI command. Target is the job token as typed, or null when omitted (the runner rejects
/// a missing target with a usage error); resolution to a JobLookup happens in the runner, where the
/// registered namespaces are known. Take and Cursor page the events verb; Force lets deploy and
/// migrate deploy an older build and contract drift that ContractDriftMode.Fail refuses, and DryRun runs
/// deploy and rolls it back. Actor is a control's --actor, or null when omitted (the runner then
/// records the operating system's user name). InputJson, IdempotencyKey, and TenantName are the enqueue verb's.
/// </summary>
internal sealed class CliCommand
{
    public readonly CliVerb Verb;
    public readonly string? Target;
    public readonly string? SignalName;
    public readonly string? SignalValue;
    public readonly string? Reason;
    public readonly string? Namespace;
    public readonly bool Json;
    public readonly int? Take;
    public readonly string? Cursor;
    public readonly bool Break;
    public readonly bool Force;
    public readonly string? Actor;
    public readonly bool DryRun;
    public readonly CliScheduleOptions? Schedule;
    public readonly string? InputJson;
    public readonly string? IdempotencyKey;
    public readonly string? TenantName;

    /// <summary>The start of the names sequence list keeps, or null for all of them.</summary>
    public readonly string? NamePrefix;

    /// <summary>The number sequence ensure brings its sequence to; null on every other verb.</summary>
    public readonly long? AtLeast;

    public CliCommand(
        CliVerb Verb,
        string? Target,
        string? SignalName,
        string? SignalValue,
        string? Reason,
        string? Namespace,
        bool Json,
        int? Take = null,
        string? Cursor = null,
        bool Break = false,
        bool Force = false,
        string? Actor = null,
        bool DryRun = false,
        CliScheduleOptions? Schedule = null,
        string? InputJson = null,
        string? IdempotencyKey = null,
        string? TenantName = null,
        string? NamePrefix = null,
        long? AtLeast = null
    )
    {
        this.Verb = Verb;
        this.Target = Target;
        this.SignalName = SignalName;
        this.SignalValue = SignalValue;
        this.Reason = Reason;
        this.Namespace = Namespace;
        this.Json = Json;
        this.Take = Take;
        this.Cursor = Cursor;
        this.Break = Break;
        this.Force = Force;
        this.Actor = Actor;
        this.DryRun = DryRun;
        this.Schedule = Schedule;
        this.InputJson = InputJson;
        this.IdempotencyKey = IdempotencyKey;
        this.TenantName = TenantName;
        this.NamePrefix = NamePrefix;
        this.AtLeast = AtLeast;
    }

    /// <summary>Whether the verb only reads the ledger: nothing it runs writes, so its database can be opened read-only.</summary>
    public bool IsRead =>
        Verb
            is CliVerb.Info
                or CliVerb.Status
                or CliVerb.Input
                or CliVerb.Result
                or CliVerb.Events
                or CliVerb.Explain
                or CliVerb.ScheduleList
                or CliVerb.ScheduleGet
                or CliVerb.SchedulePreview
                or CliVerb.SequenceList
                or CliVerb.SequenceGet;
}
