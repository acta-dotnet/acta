namespace Acta;

/// <summary>
/// Per-worker configuration passed to <see cref="IActaBuilder.AddWorker{TManifest}(System.Action{IWorkerBuilder})"/>:
/// the worker's alert channels, outbox relay, and the owner team and description its namespace row records.
/// </summary>
public interface IWorkerBuilder
{
    /// <summary>
    /// Declares an alert delivery channel for this worker namespace: process configuration, not a database row, since
    /// alert rows persist only the channel name and delivery resolves it from the worker's startup configuration.
    /// <paramref name="transportKind"/> selects the registered <c>IAlertTransport</c> (built-ins
    /// <see cref="AlertTransportKinds.Log"/> and <see cref="AlertTransportKinds.SlackWebhook"/>) and
    /// <paramref name="endpoint"/> is its target, such as a Slack webhook URL. An implicit <c>"default"</c> channel on
    /// the log transport takes every alert without an explicit channel; declaring <c>"default"</c> here replaces it.
    /// </summary>
    IWorkerBuilder AddAlertChannel(string name, string transportKind, string endpoint, Action<AlertChannelOptions>? configure = null);

    /// <summary>
    /// Attach a single external-outbox relay source to this worker namespace: the relay claims due <c>acta_outbox</c>
    /// rows, translates them, and enqueues into the ledger via <c>sys.outbox</c>. Registration adds <c>sys.outbox</c>
    /// with its crash recovery and <c>sys.alerts</c> dependencies even when automatic framework-job registration
    /// is off, and never forces <c>sys.retention</c>. A namespace registers zero or one source; the source provider is
    /// selected on <paramref name="configure"/> and is independent of the ledger provider. Nothing connects to the
    /// source at startup; connectivity and shape are validated inside <c>sys.outbox</c>.
    /// </summary>
    IWorkerBuilder AddOutboxRelay(string sourceName, Action<IOutboxSourceBuilder> configure);

    /// <summary>
    /// Declares a recurring cron or interval schedule for the named job in this worker's manifest, using the same
    /// expression rules and defaults as <see cref="ScheduleAttribute"/>. Use this when schedules come from startup
    /// configuration or feature flags; omitting a previously registered schedule on a later deploy orphans it.
    /// </summary>
    IWorkerBuilder AddSchedule(string jobName, string scheduleName, string expression, Action<ScheduleOptions>? configure = null);

    /// <summary>
    /// Declares a calendar-driven schedule for the named job in this worker's manifest, firing on the dates of the
    /// named published calendar. The calendar must already be published in this worker's namespace or shared in
    /// <c>sys</c> before deploy.
    /// </summary>
    IWorkerBuilder AddCalendarSchedule(string jobName, string scheduleName, string calendarName, Action<ScheduleOptions>? configure = null);

    /// <summary>
    /// Declares a recurring cron or interval schedule for the single job in this worker's manifest whose input type is
    /// <typeparamref name="TInput"/>. Startup fails if zero or more than one job in the manifest takes
    /// <typeparamref name="TInput"/>.
    /// </summary>
    IWorkerBuilder AddSchedule<TInput>(string scheduleName, string expression, Action<ScheduleOptions>? configure = null);

    /// <summary>
    /// Declares a calendar-driven schedule for the single job in this worker's manifest whose input type is
    /// <typeparamref name="TInput"/>. Startup fails if zero or more than one job in the manifest takes
    /// <typeparamref name="TInput"/>, or if the calendar is not published in this worker's namespace or shared in
    /// <c>sys</c> before deploy.
    /// </summary>
    IWorkerBuilder AddCalendarSchedule<TInput>(string scheduleName, string calendarName, Action<ScheduleOptions>? configure = null);

    /// <summary>
    /// Optional owning team recorded on the <c>namespaces</c> row. Must be non-whitespace when supplied. Every deploy
    /// rewrites a value set here; left unset, the value an operator set through the namespace update stays.
    /// </summary>
    string? OwnerTeam { get; set; }

    /// <summary>
    /// Optional human description recorded on the <c>namespaces</c> row. Max 512 characters. Every deploy rewrites a
    /// value set here; left unset, the value an operator set through the namespace update stays.
    /// </summary>
    string? Description { get; set; }
}

/// <summary>
/// Optional settings for a schedule declared via <c>IWorkerBuilder.AddSchedule</c> or
/// <c>IWorkerBuilder.AddCalendarSchedule</c>. Defaults match <see cref="ScheduleAttribute"/>.
/// </summary>
public sealed class ScheduleOptions
{
    /// <summary>
    /// IANA time-zone id (e.g. <c>"Europe/Ljubljana"</c>) or <c>"UTC"</c> for cron, calendar, and availability
    /// evaluation; Windows ids and <c>"localtime"</c> are refused. Defaults to <c>"UTC"</c>; null or blank also
    /// resolves to <c>"UTC"</c>.
    /// </summary>
    public string? TimeZoneId { get; set; } = "UTC";

    /// <summary>
    /// How missed occurrences after downtime or a pause are handled. Defaults to <see cref="MisfireStrategy.CatchUpOnce"/>.
    /// </summary>
    public MisfireStrategy MisfireStrategy { get; set; } = MisfireStrategy.CatchUpOnce;

    /// <summary>
    /// Maximum unsettled root jobs this schedule may hold at once. Defaults to 1; permanent delivery allows only 1.
    /// </summary>
    public int MaxOutstanding { get; set; } = 1;

    /// <summary>
    /// What admission does when <see cref="MaxOutstanding"/> is already occupied. Defaults to
    /// <see cref="ScheduleFullBehavior.Wait"/>.
    /// </summary>
    public ScheduleFullBehavior FullBehavior { get; set; } = ScheduleFullBehavior.Wait;

    /// <summary>
    /// Optional age past a nominal occurrence after which admission drops it instead of running it late. Must be a
    /// positive whole number of seconds when set, and paired with <see cref="ExpireAction"/>.
    /// </summary>
    public TimeSpan? ExpireAfter { get; set; }

    /// <summary>
    /// What follows an expired occurrence: <see cref="ScheduleExpireAction.Continue"/> or
    /// <see cref="ScheduleExpireAction.Pause"/>. Required when <see cref="ExpireAfter"/> is set.
    /// </summary>
    public ScheduleExpireAction ExpireAction { get; set; } = ScheduleExpireAction.Unspecified;

    /// <summary>
    /// Optional availability calendar name gating when occurrences may fire. Null means always available.
    /// </summary>
    public string? Availability { get; set; }

    /// <summary>
    /// Optional inclusive UTC lower bound on occurrences. Null means no lower bound.
    /// </summary>
    public DateTimeOffset? StartAtUtc { get; set; }

    /// <summary>
    /// Optional exclusive UTC upper bound on occurrences. Null means no upper bound.
    /// </summary>
    public DateTimeOffset? EndBeforeUtc { get; set; }

    /// <summary>
    /// Optional human-readable explanation stored on the schedule row. Max 512 characters; blank is treated as null.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Environments in which this schedule registers; null or empty means every environment. Matched case-insensitively
    /// against <see cref="JobsOptions.EnvironmentName"/>.
    /// </summary>
    public IReadOnlyList<string>? Environments { get; set; }
}

/// <summary>
/// Optional settings for a channel declared via <c>IWorkerBuilder.AddAlertChannel</c>. Defaults route
/// every severity to an enabled channel.
/// </summary>
public sealed class AlertChannelOptions
{
    /// <summary>
    /// Delivery-side severity floor: alerts below this severity are not delivered to the channel.
    /// Default <see cref="AlertSeverity.Info"/> delivers everything.
    /// </summary>
    public AlertSeverity MinSeverity { get; set; } = AlertSeverity.Info;

    /// <summary>
    /// Whether the channel delivers. A disabled channel stays declared, so the jobs that name it still deploy, and its alerts are suppressed. Default true.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
