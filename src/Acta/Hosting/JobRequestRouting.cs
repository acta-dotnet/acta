using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// Builds what the typed <see cref="IJobs"/> overloads pass on, and decodes what they read back. An enqueue request
/// resolves the route, serializes the input, and folds the options on; a None-format input carries
/// <see cref="JobPayload.None"/> with no serializer round-trip. A signal value serializes as JSON, and a typed read
/// decodes through its payload's own format. It routes by the manifests the process has loaded and by
/// <paramref name="held"/>, the ones a container overrides or runs a worker for, each of those under the name given there.
/// </summary>
internal sealed class JobRequestRouting(
    IJobPayloadSerializerRegistry serializers,
    IReadOnlyList<(Type Manifest, string JobNamespace, JobDescriptorManifest Descriptors)>? held = null
)
{
    private LoadedRoutes? _routes;

    /// <summary>
    /// The jobs this routing knows. One that holds nothing reads the registry the process already built, which matters
    /// to an EF Core outbox made anew for each scope; one that holds manifests builds its own once, and again when the
    /// process has loaded another manifest since.
    /// </summary>
    public JobRouteRegistry Routes
    {
        get
        {
            var loaded = JobManifestRegistry.Loaded;
            if (held is not { Count: > 0 })
            {
                return loaded.Routes;
            }

            var routes = Volatile.Read(ref _routes);
            if (routes is null || !ReferenceEquals(routes.Loaded, loaded))
            {
                var registry = JobRouteRegistry.Of(
                    loaded
                        .Manifests.Where(m => !held.Any(h => h.Manifest == m.Manifest))
                        .Select(m => (m.Descriptors.JobNamespace, m.Descriptors))
                        .Concat(held.Select(h => (h.JobNamespace, h.Descriptors))),
                    loaded.Contracts
                );
                routes = new LoadedRoutes(loaded, registry);
                Volatile.Write(ref _routes, routes);
            }
            return routes.Routes;
        }
    }

    private sealed class LoadedRoutes
    {
        public readonly JobManifestRegistry.LoadedManifests Loaded;
        public readonly JobRouteRegistry Routes;

        public LoadedRoutes(JobManifestRegistry.LoadedManifests Loaded, JobRouteRegistry Routes)
        {
            this.Loaded = Loaded;
            this.Routes = Routes;
        }
    }

    /// <summary>
    /// The request for an input whose CLR type maps to exactly one job. A generated call passed as the input, as a call
    /// named <c>input:</c> or a map's child factory returns it, is enqueued by the job it names.
    /// </summary>
    public EnqueueJobRequest FromInput<TInput>(TInput input, JobEnqueueOptions? options)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input is IJobCall call)
        {
            return call.Accept(new CallRoute(this, options));
        }

        var route = Routes.Resolve(typeof(TInput), options?.JobNamespace);
        return Request(route.Namespace, route.JobName, Serialize(route.InputFormat, input), options);
    }

    private readonly struct CallRoute(JobRequestRouting routing, JobEnqueueOptions? options) : IJobCallVisitor<EnqueueJobRequest>
    {
        public EnqueueJobRequest Visit<TInput>(JobCall<TInput> call)
            where TInput : notnull => routing.FromCall(call, options);

        public EnqueueJobRequest Visit<TInput, TResult>(JobCall<TInput, TResult> call)
            where TInput : notnull
            where TResult : notnull => routing.FromCall(call, options);
    }

    /// <summary>The request for a generated call, by the route its contract carries.</summary>
    public EnqueueJobRequest FromCall<TInput>(JobCall<TInput> call, JobEnqueueOptions? options)
        where TInput : notnull => FromContract(call.Contract.Route, call.Input, options);

    /// <inheritdoc cref="FromCall{TInput}(JobCall{TInput}, JobEnqueueOptions)"/>
    public EnqueueJobRequest FromCall<TInput, TResult>(JobCall<TInput, TResult> call, JobEnqueueOptions? options)
        where TInput : notnull
        where TResult : notnull => FromContract(call.Contract.Route, call.Input, options);

    /// <summary>
    /// The request for a contract's route. <c>JobEnqueueOptions.JobNamespace</c> sends it to the same-named job in that
    /// namespace; a container that overrides the manifest's namespace sends it there. A default call is refused here
    /// rather than by an incidental NullReferenceException downstream.
    /// </summary>
    internal EnqueueJobRequest FromContract<TInput>(JobRoute route, TInput input, JobEnqueueOptions? options)
    {
        route.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(input);

        var jobNamespace = options?.JobNamespace ?? Routes.Bind(route.Namespace, route.JobName);
        return Request(jobNamespace, route.JobName, Serialize(route.InputFormat, input), options);
    }

    /// <summary>
    /// A typed signal value as JSON through the registry, which honours UseJsonPayloads, rather than the
    /// reflection-based static helper.
    /// </summary>
    public JobPayload Json<T>(T value) =>
        serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(value ?? throw new ArgumentNullException(nameof(value)));

    /// <summary>A payload a typed read returns, decoded through the serializer of its own format.</summary>
    public T? Decode<T>(JobPayload payload) => serializers.Resolve(payload.Format.Id).Deserialize<T>(payload);

    /// <summary><see cref="TryDecodeResult{TResult}(string, string, byte, ReadOnlyMemory{byte})"/> of a row; none when there is no row.</summary>
    public (bool Found, TResult? Value) TryDecodeResult<TResult>(GetJobResultRow? row) =>
        row is null ? (false, default) : TryDecodeResult<TResult>(row.JobNamespace, row.JobName, row.FormatId, row.Data);

    /// <summary>
    /// A stored result read as <typeparamref name="TResult"/>, refused when its job produces another type. Found only when
    /// it decodes to a value: a format that decodes to null holds none, since null stores nothing.
    /// </summary>
    public (bool Found, TResult? Value) TryDecodeResult<TResult>(
        string jobNamespace,
        string jobName,
        byte formatId,
        ReadOnlyMemory<byte> data
    )
    {
        EnsureResultType<TResult>(jobNamespace, jobName);
        return Decode<TResult>(JobPayload.Trusted(JobPayloadFormat.ForId(formatId), data)) is { } value ? (true, value) : (false, default);
    }

    /// <summary>
    /// Refuses to read a known job's result as another type, a <c>T</c> result as <c>T?</c> excepted. An idempotency key
    /// shared across definitions hands back the other definition's job, and a lenient decode of its result would fill
    /// the missing members with defaults. A job no manifest this process routes by declares decodes as the caller says.
    /// </summary>
    public void EnsureResultType<TResult>(string jobNamespace, string jobName)
    {
        // Nullable is set aside on both sides, so a descriptor written with a nullable result type reads as its own type.
        static Type? Bare(Type? type) => type is null ? null : Nullable.GetUnderlyingType(type) ?? type;

        if (Routes.FindTypes(jobNamespace, jobName) is { } types && Bare(types.ResultType) != Bare(typeof(TResult)))
        {
            throw new InvalidOperationException(
                $"Job '{jobNamespace}/{jobName}' produces '{types.ResultType?.FullName ?? "no result"}', not "
                    + $"'{typeof(TResult).FullName}': wait on it with its own result type. A job an enqueue handed back "
                    + "because another definition's job holds its idempotency key is that other job."
            );
        }
    }

    /// <summary>
    /// A stored input read as <typeparamref name="TInput"/>, refused when the job carries none, and when a manifest this
    /// process routes by declares the job with another input type, for the reason <see cref="EnsureResultType{TResult}"/> gives.
    /// </summary>
    public TInput DecodeInput<TInput>(GetJobInputRow row)
    {
        if (row.Format.IsNone)
        {
            throw new InvalidOperationException(
                $"Job '{row.JobNamespace}/{row.JobName}' carries no input, so there is none to read as '{typeof(TInput).FullName}'."
            );
        }
        if (Routes.FindTypes(row.JobNamespace, row.JobName) is { } types && types.InputType != typeof(TInput))
        {
            throw new InvalidOperationException(
                $"Job '{row.JobNamespace}/{row.JobName}' takes '{types.InputType.FullName}', not '{typeof(TInput).FullName}': "
                    + "read its input as its own type. A job an enqueue handed back because another definition's job holds "
                    + "its idempotency key is that other job."
            );
        }

        return Decode<TInput>(row.Payload)!;
    }

    /// <summary>Resolves the route and serializes <paramref name="input"/> for a typed dynamic schedule upsert.</summary>
    public (string JobNamespace, string JobName, JobPayload Input) ResolveScheduleInput<TInput>(TInput input, string? jobNamespace = null)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        var route = Routes.Resolve(typeof(TInput), jobNamespace);
        return (route.Namespace, route.JobName, Serialize(route.InputFormat, input));
    }

    /// <summary>Resolves the namespace and job name for a typed dynamic schedule lookup or removal.</summary>
    public (string JobNamespace, string JobName) ResolveScheduleRoute<TInput>(string? jobNamespace = null)
        where TInput : notnull
    {
        var route = Routes.Resolve(typeof(TInput), jobNamespace);
        return (route.Namespace, route.JobName);
    }

    private JobPayload Serialize<TInput>(JobPayloadFormat format, TInput input) =>
        format.IsNone ? JobPayload.None : serializers.Resolve(format.Id).Serialize(input);

    private static EnqueueJobRequest Request(string jobNamespace, string jobName, JobPayload input, JobEnqueueOptions? options)
    {
        if (options is null)
        {
            return new EnqueueJobRequest(JobNamespace: jobNamespace, JobName: jobName, Input: input);
        }

        var idempotencyKey = (options.IdempotencyKey, options.IdempotencyBusinessKey) switch
        {
            (not null, not null) => throw new ArgumentException(
                "IdempotencyKey and IdempotencyBusinessKey are mutually exclusive.",
                nameof(options)
            ),
            (null, { } businessKey) => IdempotencyKey.ForDefinition(jobName, businessKey),
            (var key, null) => key,
        };

        return new EnqueueJobRequest(
            JobNamespace: jobNamespace,
            JobName: jobName,
            Input: input,
            IdempotencyKey: idempotencyKey,
            CorrelationKey: options.CorrelationKey,
            ConcurrencyKey: options.ConcurrencyKey,
            Priority: options.Priority,
            Tags: options.Tags,
            NextRunAtUtc: options.NextRunAtUtc,
            DelaySeconds: options.DelaySeconds,
            ParentJobId: options.ParentJobId,
            TenantName: options.TenantName,
            OverrideParentTenant: options.OverrideParentTenant,
            Lane: options.Lane
        );
    }
}
