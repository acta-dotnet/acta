using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Entry point for wiring Acta into a DI container: <c>services.AddActa(j =&gt; { j.UseSqlServer(...);
/// j.AddWorker&lt;UsersJobs&gt;(); })</c>, where <c>UsersJobs</c> is the source-generated manifest for the project's
/// namespace, not a class you write.
/// </summary>
public static class ActaServiceCollectionExtensions
{
    /// <summary>
    /// Test seam: when set, supplies the detected CLI args instead of the process command line. Local to the setting
    /// async flow, so a test that sets it never changes the host another test builds in parallel.
    /// </summary>
    internal static readonly AsyncLocal<Func<string[]?>?> CliArgsOverride = new();

    /// <summary>The arguments after <c>jobs</c> when the process was started with a CLI verb, else null.</summary>
    internal static string[]? CliInvocationArgs() =>
        CliArgsOverride.Value is { } over ? over() : CliCommandParser.DetectInvocation(Environment.GetCommandLineArgs());

    /// <summary>
    /// Registers Acta core services and applies the builder callback. May be called multiple times on the same
    /// <see cref="IServiceCollection"/> in any order across modules; registrations accumulate on one shared builder. A
    /// durable provider (<c>j.UseSqlServer(...)</c>, <c>j.UsePostgres(...)</c>, or <c>j.UseSqlite(...)</c>) or API-only
    /// hub (<c>j.AddLedger(name, l =&gt; l.UseApi(url))</c>) is validated at startup and when resolving <c>IDbSession</c>.
    /// </summary>
    public static IServiceCollection AddActa(this IServiceCollection services, Action<IActaBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = FindBuilder(services);
        if (builder is null)
        {
            builder = new ActaBuilder(services);
            services.AddSingleton(builder);
            AddRuntimeDefaults(services);
            AddOperations(services);
            AddEngineOperations(services);
            AddExecutionServices(services);
            AddSharedRegistrations(services, builder);
        }

        var workersBefore = builder.WorkerCount;
        configure(builder);

        // Reject multiple durable providers immediately so provider extensions and manual markers fail fast.
        var providerRegistrations = ActaProviderRegistration.FindAll(services);
        if (providerRegistrations.Count > 1)
        {
            throw new InvalidOperationException(
                $"AddActa requires exactly one durable provider, but found {providerRegistrations.Count}: {string.Join(", ", providerRegistrations)}."
            );
        }

        IReadOnlyList<WorkerRegistration> workers;
        try
        {
            workers = builder.Workers;
        }
        catch
        {
            builder.TruncateWorkers(workersBefore);
            throw;
        }

        var hasProvider = providerRegistrations.Count == 1;
        var hub = !hasProvider && builder.Ledgers.Values.Any(line => line.ApiUrl is not null);

        ReconcileModeRegistrations(services, builder, workers, hasProvider);
        ReconcileHostRegistrations(services, builder, hub);

        return services;
    }

    private static ActaBuilder? FindBuilder(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(ActaBuilder) && services[i].ImplementationInstance is ActaBuilder builder)
            {
                return builder;
            }
        }
        return null;
    }

    /// <summary>
    /// Adds Acta's health check, named <c>acta</c>, to the host's health checks and returns their builder: Healthy
    /// while work moves, Degraded when it does not, and failed when the ledger does not answer or a worker of this
    /// host stopped heartbeating. A failure reports <paramref name="failureStatus"/>, Unhealthy when null, and
    /// <paramref name="tags"/> are the check's tags, for an endpoint that filters by them.
    /// </summary>
    public static IHealthChecksBuilder AddActaHealthChecks(
        this IServiceCollection services,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        return services
            .AddHealthChecks()
            .Add(
                new HealthCheckRegistration(
                    ActaHealthCheck.Name,
                    sp => new ActaHealthCheck(
                        sp.GetRequiredService<IJobs>(),
                        sp.GetServices<WorkerRuntime>(),
                        sp.GetRequiredService<IOptions<JobsOptions>>()
                    ),
                    failureStatus,
                    tags
                )
            );
    }

    /// <summary>Validates that the host configured either one durable provider or a valid API-only hub.</summary>
    internal static string? ValidateHostMode(ActaBuilder builder, int providerCount)
    {
        if (providerCount > 1)
        {
            return $"AddActa requires exactly one durable provider, but found {providerCount}.";
        }
        if (providerCount == 1)
        {
            return null;
        }

        if (!builder.Ledgers.Values.Any(line => line.ApiUrl is not null))
        {
            return "AddActa requires a durable provider. Call j.UseSqlServer(...), j.UsePostgres(...), or j.UseSqlite(...) inside the configure callback. "
                + "A host with no database of its own adds its ledgers with j.AddLedger(name, l => l.UseApi(url)) instead.";
        }

        const string Fix =
            "Select the host's own provider with j.UseSqlServer(...), j.UsePostgres(...), or j.UseSqlite(...) inside the configure callback";
        if (builder.Ledgers.Values.FirstOrDefault(line => line.Provider is not null) is { } byDatabase)
        {
            return $"AddLedger(\"{byDatabase.Name}\", ...) reaches a ledger by its database, and a host that selects no provider of its own "
                + $"reaches ledgers by their API alone. {Fix}, or give the line l.UseApi(url) and no provider.";
        }

        var workers = builder.Workers;
        if (workers.Count > 0)
        {
            return $"AddWorker for namespace {string.Join(", ", workers.Select(worker => $"'{worker.NamespaceName}'"))} needs a ledger to "
                + $"run its jobs from, and this host selects no provider. {Fix}, or run the worker in the application that owns its ledger.";
        }

        return null;
    }

    /// <summary>Options and their validation, the wake transport, recovery, and the payload serializers.</summary>
    private static void AddRuntimeDefaults(IServiceCollection services)
    {
        // Register the default options so consumers can resolve IOptions<JobsOptions> even when no
        // ConfigureOptions() call lands. JobsOptionsValidator enforces every per-knob and
        // coordination-invariant rule and aggregates violations; ValidateOnStart surfaces them at host
        // start rather than first .Value read.
        services.AddOptions<JobsOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<JobsOptions>, JobsOptionsValidator>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPostConfigureOptions<JobsOptions>, HostEnvironmentJobsOptionsPostConfigure>(
                static sp => new HostEnvironmentJobsOptionsPostConfigure(sp.GetService<IHostEnvironment>())
            )
        );

        // Swappable wake transport. InProcessWakeup is the default: same-process enqueues, control
        // verbs, and completions wake local waiters (claim loops, CallAsync completion waits)
        // instantly; a transport package replaces the IWorkerWakeup registration for cross-process
        // reach. Publishes always go through WorkerWakeupPublisher (never breaks the caller, consistent
        // metrics); registered unconditionally so enqueue-only processes publish too.
        services.TryAddSingleton<IWorkerWakeup, InProcessWakeup>();
        services.TryAddSingleton<WorkerWakeupPublisher>();

        // One recovery pass, shared by the worker heartbeat that takes it and the test host's recovery drive.
        services.TryAddSingleton<RecoveryPass>();

        // The two built-in serializers register through TryAddEnumerable so the registry's
        // IEnumerable<IJobPayloadSerializer> ctor sees all of them (consumer apps add more by
        // registering additional implementations). Per-handler invokers and (de)serializers live on
        // the descriptor (generator-emitted), so no reflection invoker is registered.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobPayloadSerializer, JsonJobPayloadSerializer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobPayloadSerializer, BytesJobPayloadSerializer>());
        services.TryAddSingleton<IJobPayloadSerializerRegistry, JobPayloadSerializerRegistry>();
    }

    /// <summary>
    /// Every group with a public interface, groups in alphabetical order: each group's handlers, its shared helpers, then
    /// its operations class. <see cref="IJobs"/> is the one interface the container resolves, and reaches the other groups.
    /// </summary>
    internal static void AddOperations(IServiceCollection services)
    {
        services.TryAddSingleton<AcknowledgeAlertHandler>();
        services.TryAddSingleton<ListAlertableEventsHandler>();
        services.TryAddSingleton<GetAlertFloorHandler>();
        services.TryAddSingleton<ListPoisonAlertEventsHandler>();
        services.TryAddSingleton<GetAlertHandler>();
        services.TryAddSingleton<ListDeliverableAlertsHandler>();
        services.TryAddSingleton<ListAlertsHandler>();
        services.TryAddSingleton<RaiseAlertHandler>();
        services.TryAddSingleton<ResolveAlertHandler>();
        services.TryAddSingleton<GetAlertRefByDeduplicationKeyHandler>();
        services.TryAddSingleton<ResolveAlertsHandler>();
        services.TryAddSingleton<UpdateAlertDeliveryHandler>();
        services.TryAddSingleton<AlertsOperations>();

        services.TryAddSingleton<ListDefinitionContractsHandler>();
        services.TryAddSingleton<ListDefinitionManifestsHandler>();
        services.TryAddSingleton<GetDefinitionHandler>();
        services.TryAddSingleton<GetDefinitionInputTemplateHandler>();
        services.TryAddSingleton<GetDefinitionPerformanceHandler>();
        services.TryAddSingleton<ListDefinitionsHandler>();
        services.TryAddSingleton<RegisterDefinitionsHandler>();
        services.TryAddSingleton<GetDefinitionIdHandler>();
        services.TryAddSingleton<RetireDefinitionHandler>();
        services.TryAddSingleton<CancelDefinitionJobsHandler>();
        services.TryAddSingleton<UpdateDefinitionOverridesHandler>();
        services.TryAddSingleton<DefinitionsOperations>();

        services.TryAddSingleton<EnsureSequenceHandler>();
        services.TryAddSingleton<GetCurrentSequenceHandler>();
        services.TryAddSingleton<ListSequencesHandler>();
        services.TryAddSingleton<NextSequenceHandler>();
        services.TryAddSingleton<SequencesOperations>();

        services.TryAddSingleton<CancelJobHandler>();
        services.TryAddSingleton<EnqueueJobHandler>();
        services.TryAddSingleton<EnqueueJobsHandler>();
        services.TryAddSingleton<ListJobCheckpointsHandler>();
        services.TryAddSingleton<GetJobCheckpointValueHandler>();
        services.TryAddSingleton<ListJobStepsHandler>();
        services.TryAddSingleton<ExplainJobHandler>();
        services.TryAddSingleton<GetJobHandler>();
        services.TryAddSingleton<GetJobIdHandler>();
        services.TryAddSingleton<GetJobInputHandler>();
        services.TryAddSingleton<GetJobLineageMapHandler>();
        services.TryAddSingleton<GetJobStatusHandler>();
        services.TryAddSingleton<GetJobResultHandler>();
        services.TryAddSingleton<GetJobVariableOrDefaultHandler>();
        services.TryAddSingleton<GetJobStepResultOrDefaultHandler>();
        services.TryAddSingleton<PauseJobHandler>();
        services.TryAddSingleton<ReprioritizeJobHandler>();
        services.TryAddSingleton<RescheduleJobHandler>();
        services.TryAddSingleton<ResetJobStateHandler>();
        services.TryAddSingleton<GetJobIdByIdempotencyKeyHandler>();
        services.TryAddSingleton<GetJobIdByRefHandler>();
        services.TryAddSingleton<ListJobsByRefHandler>();
        services.TryAddSingleton<ListJobResultsHandler>();
        services.TryAddSingleton<GetJobIdBySlotHandler>();
        services.TryAddSingleton<RestartJobHandler>();
        services.TryAddSingleton<ResumeJobHandler>();
        services.TryAddSingleton<UpdateJobInputHandler>();
        services.TryAddSingleton<JobsOperations>();
        services.TryAddSingleton<IJobs>(sp => sp.GetRequiredService<JobsOperations>());

        services.TryAddSingleton<LedgerRegistry>();
        services.TryAddSingleton<GetLedgerHandler>();
        services.TryAddSingleton<GetOverviewHandler>();
        services.TryAddSingleton<ListEventsHandler>();
        services.TryAddSingleton<ListJobsHandler>();
        services.TryAddSingleton<ListLedgersHandler>();
        services.TryAddSingleton<RegisterLedgerHandler>();
        services.TryAddSingleton<LedgerOperations>();

        services.TryAddSingleton<GetNamespaceHandler>();
        services.TryAddSingleton<ListNamespacesHandler>();
        services.TryAddSingleton<ResumeNamespaceHandler>();
        services.TryAddSingleton<SuspendNamespaceHandler>();
        services.TryAddSingleton<UpdateNamespaceHandler>();
        services.TryAddSingleton<NamespacesOperations>();

        services.TryAddSingleton<ConsumeOutboxSignalHandler>();
        services.TryAddSingleton<DiscardOutboxHandler>();
        services.TryAddSingleton<GetOutboxSignalHandler>();
        services.TryAddSingleton<ListQuarantinedOutboxHandler>();
        services.TryAddSingleton<ListOutboxSourcesHandler>();
        services.TryAddSingleton<ParkOutboxSignalHandler>();
        services.TryAddSingleton<PlanOutboxSignalHandler>();
        services.TryAddSingleton<RequeueOutboxHandler>();
        services.TryAddSingleton<OutboxOperations>();

        services.TryAddSingleton<ListScheduleStatesHandler>();
        services.TryAddSingleton<ListDueSchedulesHandler>();
        services.TryAddSingleton<GetScheduleHorizonHandler>();
        services.TryAddSingleton<AdmitScheduleFiringsHandler>();
        services.TryAddSingleton<GetScheduleHandler>();
        services.TryAddSingleton<ListSchedulesHandler>();
        services.TryAddSingleton<PauseScheduleHandler>();
        services.TryAddSingleton<PreviewScheduleHandler>();
        services.TryAddSingleton<RegisterSchedulesHandler>();
        services.TryAddSingleton<GetScheduleTargetHandler>();
        services.TryAddSingleton<ResumeScheduleHandler>();
        services.TryAddSingleton<TriggerScheduleHandler>();
        services.TryAddSingleton<GetScheduleUpsertTargetHandler>();
        services.TryAddSingleton<UpsertScheduleHandler>();
        services.TryAddSingleton<RemoveScheduleHandler>();
        services.TryAddSingleton<SchedulesOperations>();

        services.TryAddSingleton<ArchiveCalendarHandler>();
        services.TryAddSingleton<GetCalendarPublicationHandler>();
        services.TryAddSingleton<ListCalendarSchedulesHandler>();
        services.TryAddSingleton<PreviewCalendarHandler>();
        services.TryAddSingleton<PublishCalendarHandler>();
        services.TryAddSingleton<CalendarSources>();
        services.TryAddSingleton<GetCalendarHandler>();
        services.TryAddSingleton<ListCalendarVersionsHandler>();
        services.TryAddSingleton<ListCalendarDependentsHandler>();
        services.TryAddSingleton<GetCalendarVersionHandler>();
        services.TryAddSingleton<ListCurrentCalendarsHandler>();
        services.TryAddSingleton<ListCalendarsHandler>();
        services.TryAddSingleton<SaveCalendarDraftHandler>();
        services.TryAddSingleton<CalendarsOperations>();

        services.TryAddSingleton<ListTagsHandler>();
        services.TryAddSingleton<RemoveTagHandler>();
        services.TryAddSingleton<ReplaceTagsHandler>();
        services.TryAddSingleton<GetTagTargetHandler>();
        services.TryAddSingleton<UpsertTagHandler>();
        services.TryAddSingleton<TagsOperations>();

        services.TryAddSingleton<GetTenantHandler>();
        services.TryAddSingleton<GetTenantNameHandler>();
        services.TryAddSingleton<ListTenantsHandler>();
        services.TryAddSingleton<RegisterTenantHandler>();
        services.TryAddSingleton<ResumeTenantHandler>();
        services.TryAddSingleton<SuspendTenantHandler>();
        services.TryAddSingleton<UpdateTenantHandler>();
        services.TryAddSingleton<TenantsOperations>();

        services.TryAddSingleton<ExtendJobLeaseHandler>();
        services.TryAddSingleton<ExtendWorkerLeasesHandler>();
        services.TryAddSingleton<GetWorkerHandler>();
        services.TryAddSingleton<ListWorkersHandler>();
        services.TryAddSingleton<MarkDeadWorkersHandler>();
        services.TryAddSingleton<ReleaseGoneWorkersHandler>();
        services.TryAddSingleton<StartWorkerHandler>();
        services.TryAddSingleton<StopWorkerHandler>();
        services.TryAddSingleton<WorkersOperations>();
    }

    /// <summary>The groups only the engine calls, in the same order as <see cref="AddOperations"/>.</summary>
    internal static void AddEngineOperations(IServiceCollection services)
    {
        services.TryAddSingleton<GetUtcNowHandler>();
        services.TryAddSingleton<ClockOperations>();
        services.AddSingleton<IClockOperations>(sp => sp.GetRequiredService<ClockOperations>());
        services.TryAddSingleton<IActaClock>(sp => sp.GetRequiredService<IClockOperations>());

        services.TryAddSingleton<RecordDeploymentHandler>();
        services.TryAddSingleton<StartDeploymentHandler>();
        services.TryAddSingleton<DeploymentsOperations>();

        services.TryAddSingleton<AccessJobCheckpointHandler>();
        services.TryAddSingleton<ArmOrConsumeJobSleepTimerHandler>();
        services.TryAddSingleton<ClaimJobHandler>();
        services.TryAddSingleton<ClaimJobsHandler>();
        services.TryAddSingleton<CompleteExecutionsHandler>();
        services.TryAddSingleton<RecordJobStepHandler>();
        services.TryAddSingleton<ListChildJobIdsHandler>();
        services.TryAddSingleton<ListChildJobsByNameHandler>();
        services.TryAddSingleton<ListJobChildLatchesHandler>();
        services.TryAddSingleton<ListStaleJobChildLatchesHandler>();
        services.TryAddSingleton<GetJobStepStateHandler>();
        services.TryAddSingleton<ReclaimStuckJobsHandler>();
        services.TryAddSingleton<GetScheduleFiringHandler>();
        services.TryAddSingleton<RecordJobNoteHandler>();
        services.TryAddSingleton<StartJobStepHandler>();
        services.TryAddSingleton<ExecutionOperations>();

        services.TryAddSingleton<AcquireLockHandler>();
        services.TryAddSingleton<AcquireLockSlotHandler>();
        services.TryAddSingleton<ReleaseLockHandler>();
        services.TryAddSingleton<ReserveRateHandler>();
        services.TryAddSingleton<LocksOperations>();

        services.TryAddSingleton<PurgeExpiredJobsHandler>();
        services.TryAddSingleton<PurgeExpiredEventsHandler>();
        services.TryAddSingleton<PurgeExpiredAlertsHandler>();
        services.TryAddSingleton<PurgeExpiredWorkersHandler>();
        services.TryAddSingleton<PurgeExpiredLocksHandler>();
        services.TryAddSingleton<PurgeUnusedLanesHandler>();
        services.TryAddSingleton<PurgeOrphanedSchedulesHandler>();
        services.TryAddSingleton<MaintenanceOperations>();

        services.TryAddSingleton<RaiseJobSignalHandler>();
        services.TryAddSingleton<ClearJobSignalHandler>();
        services.TryAddSingleton<WaitJobSignalHandler>();
        services.TryAddSingleton<SignalsOperations>();
    }

    /// <summary>Metrics, the alert transports, and the ambient JobContext.</summary>
    private static void AddExecutionServices(IServiceCollection services)
    {
        // Consumers light up the meter with WithMetrics(m => m.AddMeter(ActaMetrics.MeterName)).
        services.TryAddSingleton<ActaMetrics>();

        // Swappable alert transports: the delivery loop resolves one from the channel's transport
        // kind. The log transport is always available for defaults and tests, Slack is the built-in
        // real transport, and consumer apps can add more implementations.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAlertTransport, LogAlertTransport>());
        // Built here and not by the container, which would hand the transport the application's HttpClient: a scoped
        // one cannot enter a singleton, and its default headers would go to the webhook's host.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAlertTransport, SlackAlertTransport>(sp => new SlackAlertTransport(
                log: sp.GetService<ILogger<SlackAlertTransport>>()
            ))
        );
        services.TryAddSingleton<AlertTransportRegistry>();

        // Ambient JobContext for DI-resolved handlers (e.g. MediatR IRequestHandlers and pipeline
        // behaviors that can't take a JobContext method parameter): the runtime sets the accessor at
        // the top of each attempt scope; JobContext resolves from it. Scoped so concurrent executors,
        // each with its own attempt scope, never cross context.
        services.TryAddScoped<JobContextAccessor>();
        services.TryAddScoped<IJobContextAccessor>(static sp => sp.GetRequiredService<JobContextAccessor>());
        services.TryAddScoped<JobContext>(sp =>
            sp.GetRequiredService<IJobContextAccessor>().JobContext
            ?? throw new InvalidOperationException(
                "JobContext is only resolvable inside a job-handler attempt; it is unavailable on the root provider and on enqueue-only paths."
            )
        );
    }

    /// <summary>
    /// Builder-backed singleton registrations registered once on the first <see cref="AddActa"/> call and evaluated
    /// against the accumulated <paramref name="builder"/> state when resolved.
    /// </summary>
    private static void AddSharedRegistrations(IServiceCollection services, ActaBuilder builder)
    {
        services.TryAddSingleton(_ => new AlertChannelRegistry(builder.Workers));

        // Worker startup checks each namespace's alert routing against the declared channels.
        services.TryAddSingleton(sp => new AlertRoutingCheck(
            sp.GetRequiredService<AlertChannelRegistry>(),
            sp.GetRequiredService<IOptions<JobsOptions>>(),
            sp.GetService<ILogger<AlertRoutingCheck>>()
        ));

        // The deploy and migrate verbs, and a start under MigrateOnStartup, write each declared worker's catalog through this.
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<JobsOptions>>();
            var log = (ILogger?)sp.GetService<ILogger<CatalogDeployer>>() ?? NullLogger.Instance;
            return new CatalogDeployer(
                new CatalogRegistrar(
                    sp.GetRequiredService<DefinitionsOperations>(),
                    sp.GetRequiredService<SchedulesOperations>(),
                    sp.GetRequiredService<IJobPayloadSerializerRegistry>(),
                    options,
                    sp.GetRequiredService<CalendarsOperations>()
                ),
                sp.GetRequiredService<DeploymentsOperations>(),
                sp.GetRequiredService<LedgerOperations>(),
                sp.GetRequiredService<LedgerRegistry>(),
                sp.GetRequiredService<IDbSession>(),
                sp.GetRequiredService<IActaClock>(),
                options,
                builder.Workers,
                log
            );
        });

        // Every typed enqueue and read routes by the manifests the process has loaded, and by the ones this container
        // overrides or runs a worker for under the names it gives them.
        services.TryAddSingleton(sp => new PeerLedgers(sp, builder.Ledgers));
        services.TryAddSingleton(sp => new JobRequestRouting(sp.GetRequiredService<IJobPayloadSerializerRegistry>(), builder.Held));

        // The reflection-off JSON check of every job a worker runs or this container routes to. It rides JobsOptions
        // validation because every host runs that as it starts, the CLI and the test host included.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<JobsOptions>, JsonMetadataValidator>(sp => new JsonMetadataValidator(
                () => sp.GetRequiredService<JobRequestRouting>().Routes.Descriptors,
                () => sp.GetRequiredService<JobRequestRouting>().Routes.Contracts,
                sp
            ))
        );
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<JobsOptions>, ActaHostConfigurationValidator>(
                sp => new ActaHostConfigurationValidator(builder, sp)
            )
        );

        // Each behavior type was registered scoped by AddPipelineBehavior; this singleton holds only
        // the order and never captures a scope, so per-attempt resolution runs against the attempt
        // scope inside JobBehaviorPipeline.Build.
        services.TryAddSingleton(_ => new JobBehaviorPipeline(builder.PipelineBehaviors.ToArray()));
        services.TryAddSingleton(_ => new NonRetryableExceptions([.. builder.DoNotRetryTypes]));
    }

    /// <summary>
    /// Reconciles mode-dependent and per-worker registrations (provider fallbacks, ledger-line validation,
    /// per-worker runtimes, and outbox relay registry) across composable <see cref="AddActa"/> calls.
    /// </summary>
    private static void ReconcileModeRegistrations(
        IServiceCollection services,
        ActaBuilder builder,
        IReadOnlyList<WorkerRegistration> workers,
        bool hasProvider
    )
    {
        var next = new List<ServiceDescriptor>();
        if (!hasProvider)
        {
            next.Add(
                ServiceDescriptor.Singleton<IDbSession>(sp =>
                    ValidateHostMode(builder, sp.GetServices<SelectedProvider>().Count()) is { } error
                        ? throw new InvalidOperationException(error)
                        : new NoLedgerSession()
                )
            );
            next.Add(ServiceDescriptor.Singleton(new SqlProviderOptions()));
            next.Add(ServiceDescriptor.Singleton(new SqlResourceCatalog(typeof(SqlResourceCatalog).Assembly, "none", schema: null)));
        }
        else
        {
            next.Add(ServiceDescriptor.Singleton<IValidateOptions<SqlProviderOptions>>(new LedgerLinesValidator(builder.Ledgers)));
        }

        foreach (var worker in workers)
        {
            var captured = worker;
            next.Add(ServiceDescriptor.Singleton(sp => new WorkerRuntime(sp, captured)));
        }

        if (workers.Any(w => w.Relay is not null))
        {
            next.Add(
                ServiceDescriptor.Singleton(sp => new OutboxRelayRegistry(
                    builder.Workers,
                    sp.GetRequiredService<JobsOperations>,
                    sp.GetService<ILoggerFactory>(),
                    sp.GetService<IJobPayloadSerializerRegistry>()
                ))
            );
        }

        builder.ReplaceReconciledDescriptors(services, next);
    }

    /// <summary>The process host: a CLI verb when opted in via <see cref="IActaBuilder.AddCli"/> and invoked with <c>jobs</c>, else the worker host.</summary>
    private static void ReconcileHostRegistrations(IServiceCollection services, ActaBuilder builder, bool hub)
    {
        var firstHostedIndex = builder.ClearReconciledHostDescriptors(services);

        if (builder.TryRegisterCli is not null)
        {
            var beforeCount = services.Count;
            if (builder.TryRegisterCli.Invoke(services, builder, hub))
            {
                var added = new List<ServiceDescriptor>(services.Count - beforeCount);
                for (var i = beforeCount; i < services.Count; i++)
                {
                    added.Add(services[i]);
                }
                // Keep only the CLI hosted service in its first position so later AddActa calls do not place it behind
                // application hosted services, while leaving read-only PostConfigure at the end after application overrides.
                if (firstHostedIndex >= 0 && firstHostedIndex < beforeCount)
                {
                    var insertAt = firstHostedIndex;
                    foreach (var descriptor in added)
                    {
                        if (descriptor.ServiceType == typeof(IHostedService))
                        {
                            services.Remove(descriptor);
                            services.Insert(insertAt++, descriptor);
                        }
                    }
                }
                builder.SetReconciledHostDescriptors(added);
                builder.RemoveWorkerHostDescriptor(services);
                return;
            }
        }

        if (hub)
        {
            builder.RemoveWorkerHostDescriptor(services);
            return;
        }

        builder.EnsureWorkerHostDescriptor(services);
    }

    private sealed class ActaHostConfigurationValidator(ActaBuilder builder, IServiceProvider sp) : IValidateOptions<JobsOptions>
    {
        public ValidateOptionsResult Validate(string? name, JobsOptions options) =>
            ValidateHostMode(builder, sp.GetServices<SelectedProvider>().Count()) is { } error
                ? ValidateOptionsResult.Fail(error)
                : ValidateOptionsResult.Success;
    }

    private sealed class HostEnvironmentJobsOptionsPostConfigure(IHostEnvironment? environment) : IPostConfigureOptions<JobsOptions>
    {
        public void PostConfigure(string? name, JobsOptions options) => options.ApplyDefaultEnvironmentName(environment?.EnvironmentName);
    }
}
