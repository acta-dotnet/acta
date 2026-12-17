using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Cronos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Acta;

/// <summary>
/// Default <see cref="IActaBuilder"/> implementation. Constructed by
/// <see cref="ActaServiceCollectionExtensions.AddActa"/>; never instantiated directly by
/// consumer code.
/// </summary>
internal sealed class ActaBuilder(IServiceCollection services) : IActaBuilder
{
    private readonly List<(Type Manifest, WorkerRegistration Worker)> _workers = [];
    private readonly NamespaceOverrides _overrides = new();
    private readonly List<Func<IServiceProvider, IJobPipelineBehavior>> _pipelineBehaviors = [];
    private readonly HashSet<Type> _pipelineBehaviorTypes = [];
    private readonly HashSet<Type> _doNotRetryTypes = [];
    private readonly Dictionary<string, LedgerBuilder> _ledgers = new(StringComparer.Ordinal);
    private readonly List<ServiceDescriptor> _reconciledDescriptors = [];
    private readonly List<ServiceDescriptor> _reconciledHostDescriptors = [];
    private ServiceDescriptor? _workerHostDescriptor;

    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// Workers declared via <c>AddWorker</c>, in declaration order, each under its manifest's override, whichever of the
    /// two calls came first, or else the namespace the manifest declares. Read by
    /// <see cref="ActaServiceCollectionExtensions.AddActa"/> after the configure callback to fan out one
    /// <c>WorkerRuntime</c> per worker; a second worker for one namespace throws here.
    /// </summary>
    internal IReadOnlyList<WorkerRegistration> Workers
    {
        get
        {
            List<WorkerRegistration> workers = [];
            foreach (var (manifest, worker) in _workers)
            {
                var jobNamespace = NamespaceOf(manifest, worker.Manifest);
                if (workers.Exists(w => string.Equals(w.NamespaceName, jobNamespace, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"A worker for namespace '{jobNamespace}' is already registered. Each worker in a process must own a distinct namespace."
                    );
                }
                workers.Add(worker with { NamespaceName = jobNamespace });
            }
            return workers;
        }
    }

    /// <summary>
    /// Every manifest this container runs a worker for or overrides, by its type, under the namespace its jobs run in
    /// here, workers first and each manifest once. The container routes by these and by the manifests the process has
    /// loaded.
    /// </summary>
    internal IReadOnlyList<(Type Manifest, string JobNamespace, JobDescriptorManifest Descriptors)> Held =>
        [
            .. _workers.Select(w => (w.Manifest, NamespaceOf(w.Manifest, w.Worker.Manifest), w.Worker.Manifest)),
            .. _overrides.Held.Where(o => !_workers.Exists(w => w.Manifest == o.Manifest)),
        ];

    /// <summary>
    /// Pipeline-behavior resolvers in registration order (outermost first). Read by
    /// <see cref="ActaServiceCollectionExtensions.AddActa"/> to construct the per-worker
    /// <c>JobBehaviorPipeline</c>.
    /// </summary>
    internal IReadOnlyList<Func<IServiceProvider, IJobPipelineBehavior>> PipelineBehaviors => _pipelineBehaviors;

    /// <summary>
    /// The exception types declared via <c>DoNotRetry</c>. Read by <see cref="ActaServiceCollectionExtensions.AddActa"/> to
    /// build the <c>NonRetryableExceptions</c> every worker classifies with.
    /// </summary>
    internal IReadOnlyCollection<Type> DoNotRetryTypes => _doNotRetryTypes;

    /// <summary>The ledgers declared via <c>AddLedger</c>, by name. Read by <see cref="ActaServiceCollectionExtensions.AddActa"/>.</summary>
    internal IReadOnlyDictionary<string, LedgerBuilder> Ledgers => _ledgers;

    /// <summary>
    /// Set by <see cref="AddCli"/> so <c>AddActa</c> never references the CLI's host and verbs when the host does not opt
    /// in.
    /// </summary>
    internal Func<IServiceCollection, ActaBuilder, bool, bool>? TryRegisterCli { get; private set; }

    /// <summary>Current count of declared workers before a composable <c>AddActa</c> callback completes.</summary>
    internal int WorkerCount => _workers.Count;

    /// <summary>What a message that names a <c>jobs</c> verb adds, since a host without <see cref="AddCli"/> starts its workers instead.</summary>
    internal const string CliVerbNeeds = "the app calls AddCli() in AddActa for it";

    internal void TruncateWorkers(int count)
    {
        if (_workers.Count > count)
        {
            _workers.RemoveRange(count, _workers.Count - count);
        }
    }

    internal void ReplaceReconciledDescriptors(IServiceCollection services, List<ServiceDescriptor> next)
    {
        foreach (var descriptor in _reconciledDescriptors)
        {
            services.Remove(descriptor);
        }
        _reconciledDescriptors.Clear();
        foreach (var descriptor in next)
        {
            services.Add(descriptor);
            _reconciledDescriptors.Add(descriptor);
        }
    }

    internal int ClearReconciledHostDescriptors(IServiceCollection services)
    {
        var hostedServiceIndex = -1;
        foreach (var descriptor in _reconciledHostDescriptors)
        {
            var index = services.IndexOf(descriptor);
            if (index >= 0)
            {
                if (descriptor.ServiceType == typeof(IHostedService) && (hostedServiceIndex < 0 || index < hostedServiceIndex))
                {
                    hostedServiceIndex = index;
                }
                services.RemoveAt(index);
            }
        }
        _reconciledHostDescriptors.Clear();
        return hostedServiceIndex;
    }

    internal void SetReconciledHostDescriptors(IEnumerable<ServiceDescriptor> descriptors)
    {
        _reconciledHostDescriptors.Clear();
        _reconciledHostDescriptors.AddRange(descriptors);
    }

    internal void EnsureWorkerHostDescriptor(IServiceCollection services)
    {
        if (_workerHostDescriptor is not null && services.Contains(_workerHostDescriptor))
        {
            return;
        }
        _workerHostDescriptor = ServiceDescriptor.Singleton<IHostedService, WorkerRuntimeHost>();
        services.Add(_workerHostDescriptor);
    }

    internal void RemoveWorkerHostDescriptor(IServiceCollection services)
    {
        if (_workerHostDescriptor is null)
        {
            return;
        }
        services.Remove(_workerHostDescriptor);
        _workerHostDescriptor = null;
    }

    public IActaBuilder AddCli()
    {
        TryRegisterCli = CliCommandHost.TryRegister;
        return this;
    }

    public IActaBuilder AddLedger(string name, Action<ILedgerBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(configure);
        var ledger = new LedgerBuilder(name.Trim().ToLowerInvariant());
        if (!NameSyntax.IsLedgerName(ledger.Name))
        {
            throw new ArgumentException(
                $"'{name}' is not a ledger name: a letter, then at most 15 letters, digits, or hyphens, the last not a hyphen.",
                nameof(name)
            );
        }

        configure(ledger);
        if (ledger.Provider is null && ledger.ApiUrl is null)
        {
            throw new InvalidOperationException(
                $"AddLedger(\"{ledger.Name}\", ...) selected no provider and no API. Call l.UseSqlServer(...), l.UsePostgres(...), "
                    + "l.UseSqlite(...), or l.UseApi(url) inside its callback."
            );
        }

        if (!_ledgers.TryAdd(ledger.Name, ledger))
        {
            throw new InvalidOperationException($"A ledger '{ledger.Name}' is already registered on this host.");
        }

        return this;
    }

    public IActaBuilder ConfigureOptions(Action<JobsOptions> configure)
    {
        Services.Configure(configure);
        return this;
    }

    public IActaBuilder AddWorker<TManifest>(Action<IWorkerBuilder>? configure = null)
        where TManifest : class, IJobManifest
    {
        var builder = new WorkerBuilder();
        configure?.Invoke(builder);

        if (builder.OwnerTeam is not null && string.IsNullOrWhiteSpace(builder.OwnerTeam))
        {
            throw new ArgumentException("ownerTeam, when supplied, must be non-whitespace.", nameof(configure));
        }
        if (builder.Description is { Length: > TextLimits.NamespaceDescription })
        {
            throw new ArgumentException(
                $"Description must be <= {TextLimits.NamespaceDescription} characters ({builder.Description.Length} given).",
                nameof(configure)
            );
        }

        // Registered under the namespace the manifest declares; reading the workers applies an override, whenever it came.
        var manifest = TManifest.Descriptors;
        var worker = new WorkerRegistration(
            manifest.JobNamespace,
            builder.OwnerTeam,
            builder.Description,
            manifest,
            builder.AlertChannels,
            builder.Relay,
            builder.Schedules
        );
        _workers.Add((typeof(TManifest), worker));
        return this;
    }

    public IActaBuilder OverrideNamespace<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest
    {
        _overrides.Add<TManifest>(jobNamespace);
        return this;
    }

    public IActaBuilder AddPayloadSerializer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSerializer>()
        where TSerializer : class, IJobPayloadSerializer
    {
        Services.AddSingleton<IJobPayloadSerializer, TSerializer>();
        return this;
    }

    public IActaBuilder UseJsonPayloads(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        // Registered after AddActa's built-in json serializer; the registry is last-wins per format id.
        Services.AddSingleton<IJobPayloadSerializer>(JsonJobPayloadSerializer.WithResolver(resolver));
        return this;
    }

    public IActaBuilder AddPipelineBehavior<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped
    )
        where TBehavior : class, IJobPipelineBehavior
    {
        if (_pipelineBehaviorTypes.Add(typeof(TBehavior)))
        {
            Services.Add(new ServiceDescriptor(typeof(TBehavior), typeof(TBehavior), lifetime));
            _pipelineBehaviors.Add(static sp => sp.GetRequiredService<TBehavior>());
        }
        return this;
    }

    public IActaBuilder DoNotRetry<TException>()
        where TException : Exception
    {
        _doNotRetryTypes.Add(typeof(TException));
        return this;
    }

    /// <summary>
    /// The namespace <paramref name="manifest"/>'s jobs run in here: the one this container overrides it with, else the
    /// one <paramref name="descriptors"/> declares.
    /// </summary>
    private string NamespaceOf(Type manifest, JobDescriptorManifest descriptors) =>
        _overrides.Of(manifest) ?? NameSyntax.Canonicalize(descriptors.JobNamespace, nameof(descriptors.JobNamespace), reserveSystem: true);
}

/// <summary>
/// Default <see cref="IWorkerBuilder"/> implementation. Collects the worker's identity, alert channels, and relay for
/// <c>ActaBuilder.AddWorker</c> to fold into a <c>WorkerRegistration</c>; never instantiated by consumer code.
/// </summary>
internal sealed class WorkerBuilder : IWorkerBuilder
{
    private readonly List<AlertChannelDeclaration> _alertChannels = [];
    private readonly List<WorkerScheduleDeclaration> _schedules = [];

    public string? OwnerTeam { get; set; }

    public string? Description { get; set; }

    internal IReadOnlyList<AlertChannelDeclaration> AlertChannels => _alertChannels;

    internal IReadOnlyList<WorkerScheduleDeclaration> Schedules => _schedules;

    internal OutboxRelayRegistration? Relay { get; private set; }

    public IWorkerBuilder AddAlertChannel(string name, string transportKind, string endpoint, Action<AlertChannelOptions>? configure = null)
    {
        // Channel name and transport kind are operator-stable kebab identifiers (like job, schedule, and
        // format names); kebab rejects the underscore-prefixed framework reserved shape. Endpoint is a
        // free-form transport target (URL, ARN, address), so only non-empty is required.
        name = NameSyntax.Canonicalize(name, nameof(name));
        transportKind = NameSyntax.Canonicalize(transportKind, nameof(transportKind));
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

        var options = new AlertChannelOptions();
        configure?.Invoke(options);

        // Last declaration of a name wins (the builder snapshots; no throw on a re-declared channel).
        _alertChannels.RemoveAll(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        _alertChannels.Add(new AlertChannelDeclaration(name, transportKind, endpoint, options.Enabled, options.MinSeverity));
        return this;
    }

    public IWorkerBuilder AddOutboxRelay(string sourceName, Action<IOutboxSourceBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (Relay is not null)
        {
            throw new InvalidOperationException(
                "A worker namespace registers at most one outbox relay source in v1. Call AddOutboxRelay once per worker."
            );
        }

        // Source name is an operator-stable kebab identifier, like job/schedule/channel names.
        sourceName = NameSyntax.Canonicalize(sourceName, nameof(sourceName));

        // The provider extension (source.UseXxx) sets the builder's single store factory, not a shared
        // container registration: each namespace's relay keeps a distinct factory instead of one
        // winner-takes-all singleton. A supported multi-worker host attaches one source per namespace, so
        // the factory is carried on the per-namespace registration.
        var source = new OutboxSourceBuilder(sourceName);
        configure(source);

        ValidateOverride(source.Schema, "schema");
        ValidateOverride(source.Table, "table");

        if (source.QuarantineThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(configure),
                source.QuarantineThreshold,
                $"Outbox relay source '{sourceName}' sets a QuarantineThreshold of {source.QuarantineThreshold}. "
                    + "The threshold is the failure count at which a row quarantines and must be at least 1."
            );
        }

        var factory = source.StoreFactory
            ?? throw new InvalidOperationException(
                $"Outbox relay source '{sourceName}' selects no provider. Call exactly one of "
                    + "source.UsePostgres/UseSqlServer/UseSqlite."
            );

        Relay = new OutboxRelayRegistration(sourceName, source.Schema, source.Table, source.QuarantineThreshold, factory);
        return this;
    }

    public IWorkerBuilder AddSchedule(string jobName, string scheduleName, string expression, Action<ScheduleOptions>? configure = null)
    {
        jobName = NameSyntax.Canonicalize(jobName, nameof(jobName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        return AddExpressionSchedule(jobName, inputType: null, scheduleName, expression, configure);
    }

    public IWorkerBuilder AddCalendarSchedule(
        string jobName,
        string scheduleName,
        string calendarName,
        Action<ScheduleOptions>? configure = null
    )
    {
        jobName = NameSyntax.Canonicalize(jobName, nameof(jobName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        return AddCalendarScheduleCore(jobName, inputType: null, scheduleName, calendarName, configure);
    }

    public IWorkerBuilder AddSchedule<TInput>(string scheduleName, string expression, Action<ScheduleOptions>? configure = null) =>
        AddExpressionSchedule(jobName: null, typeof(TInput), scheduleName, expression, configure);

    public IWorkerBuilder AddCalendarSchedule<TInput>(
        string scheduleName,
        string calendarName,
        Action<ScheduleOptions>? configure = null
    ) => AddCalendarScheduleCore(jobName: null, typeof(TInput), scheduleName, calendarName, configure);

    private WorkerBuilder AddExpressionSchedule(
        string? jobName,
        Type? inputType,
        string scheduleName,
        string expression,
        Action<ScheduleOptions>? configure
    )
    {
        scheduleName = NameSyntax.CanonicalizeDataName(
            scheduleName,
            nameof(scheduleName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);

        var trimmed = expression.Trim();
        if (trimmed.Length > NameSyntax.ExtendedMaxLength)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' expression must be <= {NameSyntax.ExtendedMaxLength} characters ({trimmed.Length} given).",
                nameof(expression)
            );
        }

        var kind = NextOccurrenceCalculator.InferKind(trimmed);

        if (kind == ScheduleExpressionKind.Interval)
        {
            TimeSpan span;
            try
            {
                span = NextOccurrenceCalculator.ParseInterval(trimmed);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                throw new ArgumentException(
                    $"Schedule '{scheduleName}' interval '{trimmed}' is invalid: {ex.Message}",
                    nameof(expression),
                    ex
                );
            }

            if (span < TimeSpan.FromSeconds(1))
            {
                throw new ArgumentException(
                    $"Schedule '{scheduleName}' interval '{trimmed}' must be at least 1 second.",
                    nameof(expression)
                );
            }
        }
        else
        {
            try
            {
                _ = NextOccurrenceCalculator.ParseCron(trimmed);
            }
            catch (CronFormatException ex)
            {
                throw new ArgumentException($"Schedule '{scheduleName}' cron '{trimmed}' is invalid: {ex.Message}", nameof(expression), ex);
            }
        }

        return AddScheduleCore(jobName, inputType, scheduleName, trimmed, kind, configure);
    }

    private WorkerBuilder AddCalendarScheduleCore(
        string? jobName,
        Type? inputType,
        string scheduleName,
        string calendarName,
        Action<ScheduleOptions>? configure
    )
    {
        scheduleName = NameSyntax.CanonicalizeDataName(
            scheduleName,
            nameof(scheduleName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );
        calendarName = NameSyntax.Canonicalize(calendarName, nameof(calendarName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        return AddScheduleCore(jobName, inputType, scheduleName, calendarName, ScheduleExpressionKind.Calendar, configure);
    }

    private WorkerBuilder AddScheduleCore(
        string? jobName,
        Type? inputType,
        string scheduleName,
        string expression,
        ScheduleExpressionKind kind,
        Action<ScheduleOptions>? configure
    )
    {
        var options = new ScheduleOptions();
        configure?.Invoke(options);

        var timeZoneId = string.IsNullOrWhiteSpace(options.TimeZoneId) ? "UTC" : options.TimeZoneId.Trim();
        if (timeZoneId.Length > NameSyntax.ExtendedMaxLength)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' TimeZoneId must be <= {NameSyntax.ExtendedMaxLength} characters ({timeZoneId.Length} given).",
                nameof(configure)
            );
        }
        if (!Ascii.IsValid(timeZoneId) || timeZoneId.AsSpan().ContainsAnyExceptInRange((char)0x20, (char)0x7E))
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' TimeZoneId '{timeZoneId}' holds a character outside printable ASCII. No time zone id does.",
                nameof(configure)
            );
        }
        if (!TimeZoneSyntax.IsValidIanaOrUtc(timeZoneId))
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' TimeZoneId '{timeZoneId}' is not a valid IANA time-zone id. Use \"UTC\" or an IANA zone id such as \"Europe/Ljubljana\".",
                nameof(configure)
            );
        }

        if (!options.MisfireStrategy.IsSpecified)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' declares MisfireStrategy {options.MisfireStrategy}, which is not a valid strategy.",
                nameof(configure)
            );
        }

        if (options.MaxOutstanding < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(configure),
                options.MaxOutstanding,
                $"Schedule '{scheduleName}' MaxOutstanding must be at least 1 ({options.MaxOutstanding} given)."
            );
        }

        if (!options.FullBehavior.IsSpecified)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' declares FullBehavior {options.FullBehavior}, which is not a valid behavior.",
                nameof(configure)
            );
        }

        if (options.ExpireAction != ScheduleExpireAction.Unspecified && !options.ExpireAction.IsSpecified)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' declares ExpireAction {options.ExpireAction}, which is not a valid expire action.",
                nameof(configure)
            );
        }

        int? expireAfterSeconds = null;
        var expireAction = ScheduleExpireAction.Unspecified;
        if (options.ExpireAfter is { } expireAfter)
        {
            if (expireAfter <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(configure),
                    expireAfter,
                    $"Schedule '{scheduleName}' ExpireAfter must be positive."
                );
            }
            if (expireAfter.Ticks % TimeSpan.TicksPerSecond != 0)
            {
                throw new ArgumentException(
                    $"Schedule '{scheduleName}' ExpireAfter must be a whole number of seconds ({expireAfter} given).",
                    nameof(configure)
                );
            }

            var totalSeconds = expireAfter.Ticks / TimeSpan.TicksPerSecond;
            if (totalSeconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(configure),
                    expireAfter,
                    $"Schedule '{scheduleName}' ExpireAfter exceeds the maximum supported duration."
                );
            }

            if (!options.ExpireAction.IsSpecified)
            {
                throw new ArgumentException(
                    $"Schedule '{scheduleName}' sets ExpireAfter without ExpireAction (set Continue or Pause).",
                    nameof(configure)
                );
            }

            expireAfterSeconds = (int)totalSeconds;
            expireAction = options.ExpireAction;
        }
        else if (options.ExpireAction != ScheduleExpireAction.Unspecified)
        {
            throw new ArgumentException($"Schedule '{scheduleName}' sets ExpireAction without ExpireAfter.", nameof(configure));
        }

        var availability = options.Availability is null
            ? null
            : NameSyntax.Canonicalize(
                options.Availability,
                nameof(ScheduleOptions.Availability),
                NameSyntax.ExtendedMaxLength,
                reserveSystem: true
            );

        DateTime? startAtUtc = options.StartAtUtc?.UtcDateTime;
        DateTime? endBeforeUtc = options.EndBeforeUtc?.UtcDateTime;
        if (startAtUtc is { } start && start.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' StartAtUtc ({start:O}) is finer than a millisecond, the precision schedule bounds are stored at.",
                nameof(configure)
            );
        }
        if (endBeforeUtc is { } end && end.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' EndBeforeUtc ({end:O}) is finer than a millisecond, the precision schedule bounds are stored at.",
                nameof(configure)
            );
        }
        if (startAtUtc >= endBeforeUtc)
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' StartAtUtc ({startAtUtc:O}) must be earlier than EndBeforeUtc ({endBeforeUtc:O}).",
                nameof(configure)
            );
        }

        var description = string.IsNullOrWhiteSpace(options.Description) ? null : options.Description;
        if (description is { Length: > TextLimits.ScheduleDescription })
        {
            throw new ArgumentException(
                $"Schedule '{scheduleName}' Description must be <= {TextLimits.ScheduleDescription} characters ({description.Length} given).",
                nameof(configure)
            );
        }

        var environments = ImmutableArray<string>.Empty;
        if (options.Environments is { Count: > 0 } envList)
        {
            var envBuilder = ImmutableArray.CreateBuilder<string>(envList.Count);
            foreach (var env in envList)
            {
                if (string.IsNullOrWhiteSpace(env))
                {
                    throw new ArgumentException(
                        $"Schedule '{scheduleName}' Environments must not contain null or whitespace entries.",
                        nameof(configure)
                    );
                }

                envBuilder.Add(env);
            }

            environments = envBuilder.MoveToImmutable();
        }

        _schedules.Add(
            new WorkerScheduleDeclaration(
                jobName,
                inputType,
                scheduleName,
                expression,
                kind,
                timeZoneId,
                options.MisfireStrategy,
                options.MaxOutstanding,
                options.FullBehavior,
                expireAfterSeconds,
                expireAction,
                availability,
                startAtUtc,
                endBeforeUtc,
                description,
                environments
            )
        );
        return this;
    }

    /// <summary>
    /// Acta-owned names are lowercase: a mixed-case override survives quoted DDL but the relay
    /// interpolates it unquoted, so PostgreSQL folds it to lowercase and shape validation then
    /// fails confusingly. The same <see cref="OutboxIdentifier"/> guard backs the provider staging
    /// extensions and DDL API.
    /// </summary>
    private static void ValidateOverride(string? value, string kind)
    {
        if (value is not null)
        {
            OutboxIdentifier.Validate(value, kind);
        }
    }
}
