using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// The outbox a context configured with <c>UseActaOutbox</c> stages into: the table, and the insert of the provider
/// package that stages on the context's connection. A staged call goes where <c>IJobs</c> would enqueue it, a manifest of
/// <paramref name="overridden"/> under its override.
/// </summary>
internal sealed class ActaOutbox(
    string table,
    string? schema,
    IReadOnlyList<(Type Manifest, string JobNamespace, JobDescriptorManifest Descriptors)> overridden
)
{
    /// <summary>Fallback serializers when the context has no DI <see cref="IJobPayloadSerializerRegistry"/>.</summary>
    private static readonly JobPayloadSerializerRegistry DefaultPayloads = new([
        JsonJobPayloadSerializer.Default,
        BytesJobPayloadSerializer.Default,
    ]);

    private readonly JobRequestRouting _defaultRouting = new(DefaultPayloads, overridden);
    private readonly ConditionalWeakTable<IJobPayloadSerializerRegistry, JobRequestRouting> _routings = new();

    /// <summary>
    /// Checks a staged job now and answers the insert the save runs. A call or input built now is checked by its own
    /// route. A job the save builds, one of <paramref name="builtAtSave"/> input, is refused now only when no loaded job
    /// that takes the input is one the outbox can write, and is checked by its own route as the save builds it.
    /// </summary>
    public Func<DbTransaction, CancellationToken, Task<JobRef>> Stage<T>(
        DbContext db,
        Func<T> value,
        JobEnqueueOptions? options,
        Type? builtAtSave
    )
        where T : notnull
    {
        var name = db.GetType().Name;
        var serializers = ResolvePayloads(db);
        var routing = RoutingFor(serializers);
        if (options?.ParentJobId is not null)
        {
            throw new ArgumentException(
                $"{name} stages outbox rows, and an outbox row starts a root job: the configure callback sets no ParentJobId.",
                nameof(options)
            );
        }
        if (builtAtSave is null)
        {
            var immediate = value();
            if (immediate is IJobCall immediateCall)
            {
                Admit(name, immediateCall.Route, serializers);
            }
            else
            {
                Admit(name, routing.Routes.Resolve(typeof(T), options?.JobNamespace), serializers);
            }
        }
        else if (typeof(IJobCall).IsAssignableFrom(typeof(T)))
        {
            if (routing.Routes.RoutesTaking(builtAtSave) is { Count: > 0 } taking && !taking.Any(r => Writes(r, serializers)))
            {
                Admit(name, taking[0], serializers);
            }
        }
        else
        {
            Admit(name, routing.Routes.Resolve(typeof(T), options?.JobNamespace), serializers);
        }
        var insert = Insert(db);
        return (transaction, ct) =>
        {
            var built = value();
            ArgumentNullException.ThrowIfNull(built);
            if (built is IJobCall builtCall)
            {
                Admit(name, builtCall.Route, serializers);
            }
            else
            {
                Admit(name, routing.Routes.Resolve(typeof(T), options?.JobNamespace), serializers);
            }
            return insert(transaction, routing.FromInput(built, options), table, schema, ct);
        };
    }

    private static IJobPayloadSerializerRegistry ResolvePayloads(DbContext db) =>
        db.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()
            ?.ApplicationServiceProvider?.GetService<IJobPayloadSerializerRegistry>()
        ?? DefaultPayloads;

    private JobRequestRouting RoutingFor(IJobPayloadSerializerRegistry serializers) =>
        ReferenceEquals(serializers, DefaultPayloads)
            ? _defaultRouting
            : _routings.GetValue(serializers, s => new JobRequestRouting(s, overridden));

    private static bool Writes(JobRoute route, IJobPayloadSerializerRegistry serializers) =>
        route.InputFormat.IsNone || serializers.IsRegistered(route.InputFormat.Id);

    /// <summary>Refuses a default call, and a job whose input takes a format the outbox does not write.</summary>
    private static void Admit(string name, JobRoute route, IJobPayloadSerializerRegistry serializers)
    {
        route.ThrowIfUninitialized();
        if (!Writes(route, serializers))
        {
            throw new InvalidOperationException(
                $"Job '{route.Namespace}/{route.JobName}' takes its input as '{route.InputFormat.Name}', and {name}'s "
                    + "UseActaOutbox writes only json and bytes inputs unless a matching serializer is registered in DI: stage "
                    + "it with AddToActaOutboxAsync on the save's transaction and a payload of your own."
            );
        }
    }

    /// <summary>
    /// The insert of the provider package for the context's connection or the provider type it derives from. The package
    /// adds it as its staging type initializes, which nothing in a context's registration triggers, so the type is found by
    /// name and initialized here.
    /// </summary>
    private static Func<DbTransaction, EnqueueJobRequest, string, string?, CancellationToken, Task<JobRef>> Insert(DbContext db)
    {
        var connection = db.Database.GetDbConnection().GetType();
        var provider = connection;
        string? package;
        while ((package = Package(provider)) is null)
        {
            provider = provider.BaseType
                ?? throw new InvalidOperationException(
                    $"UseActaOutbox stages on PostgreSQL, SQL Server, and SQLite, and {db.GetType().Name} connects through {connection.FullName}."
                );
        }
        if (OutboxStaging.GetInsert(provider) is { } insert)
        {
            return insert;
        }
        // Each literal reaches the initializer call directly, which is what keeps the type's initializer through trimming.
        var staging = package switch
        {
            "Acta.Postgres" => Type.GetType("Acta.Postgres.PostgresOutboxStagingExtensions, Acta.Postgres"),
            "Acta.SqlServer" => Type.GetType("Acta.SqlServer.SqlServerOutboxStagingExtensions, Acta.SqlServer"),
            _ => Type.GetType("Acta.Sqlite.SqliteOutboxStagingExtensions, Acta.Sqlite"),
        };
        if (staging is null)
        {
            throw new InvalidOperationException(
                $"{db.GetType().Name} stages its outbox rows through the {package} package: add a reference to it."
            );
        }
        RuntimeHelpers.RunClassConstructor(staging.TypeHandle);
        return OutboxStaging.GetInsert(provider)
            ?? throw new InvalidOperationException(
                $"The loaded {package} adds no outbox insert: use the {package} version that matches Acta.EntityFrameworkCore."
            );
    }

    /// <summary>The provider package that stages on <paramref name="connection"/> when it is a provider's own connection type.</summary>
    private static string? Package(Type connection) =>
        connection.FullName switch
        {
            "Npgsql.NpgsqlConnection" => "Acta.Postgres",
            "Microsoft.Data.SqlClient.SqlConnection" => "Acta.SqlServer",
            "Microsoft.Data.Sqlite.SqliteConnection" => "Acta.Sqlite",
            _ => null,
        };
}
