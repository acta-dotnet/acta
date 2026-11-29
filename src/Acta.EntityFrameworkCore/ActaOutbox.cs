using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// The outbox a context configured with <c>UseActaOutbox</c> stages into: the jobs its references route, the table, and
/// the insert of the provider package that stages on the context's connection.
/// </summary>
internal sealed class ActaOutbox(IReadOnlyList<CatalogDeclaration> references, string table, string? schema)
{
    /// <summary>The serializers the outbox writes inputs with: JSON with Acta's default options, and bytes; neither needs a container.</summary>
    private static readonly JobPayloadSerializerRegistry Payloads = new([
        JsonJobPayloadSerializer.Default,
        BytesJobPayloadSerializer.Default,
    ]);

    /// <summary>Built at the first stage, since <c>AddDbContext</c> configures the options once per scope.</summary>
    private readonly Lazy<JobRequestRouting> _routing = new(() =>
        new JobRequestRouting(
            Payloads,
            JobTypeRegistry.Build(references),
            JobContractRegistry.Build(references),
            JobDescriptorRegistry.Build(references)
        )
    );

    /// <summary>
    /// Checks a staged job now, against what can be known before the save, and answers the insert the save runs.
    /// <paramref name="target"/> picks the jobs, by manifest and descriptor, that the call may name.
    /// </summary>
    public Func<DbTransaction, CancellationToken, Task<JobRef>> Stage(
        DbContext db,
        Func<IJobCall> call,
        Action<JobEnqueueOptionsBuilder>? configure,
        Func<Type, JobDescriptor, bool> target
    )
    {
        var name = db.GetType().Name;
        JobEnqueueOptions? options = null;
        if (configure is not null)
        {
            var builder = new JobEnqueueOptionsBuilder();
            configure(builder);
            options = builder.Build();
        }
        if (options?.ParentJobId is not null)
        {
            throw new ArgumentException(
                $"{name} stages outbox rows, and an outbox row starts a root job: the configure callback sets no ParentJobId.",
                nameof(configure)
            );
        }
        Admit(name, target, options?.JobNamespace);
        var insert = Insert(db);
        return (transaction, ct) => insert(transaction, _routing.Value.FromInput(call(), options), table, schema, ct);
    }

    /// <summary>
    /// Refuses, as routing at the save would, a call that no referenced job in its namespace can take or that names a job
    /// referenced in several without one, and a job whose input takes a format the outbox does not write. A call built at
    /// the save is checked against every referenced job that takes its input type.
    /// </summary>
    private void Admit(string name, Func<Type, JobDescriptor, bool> target, string? hint)
    {
        var jobs = (
            from reference in references
            where hint is null || reference.NamespaceName == hint
            from manifest in reference.Manifests
            from job in manifest.GetDescriptors().Descriptors
            where target(manifest.ManifestType, job)
            select (reference.NamespaceName, manifest.ManifestType, job)
        ).ToList();
        if (jobs.Count == 0)
        {
            throw new InvalidOperationException(
                $"{name}'s UseActaOutbox references no job this call can name{(hint is null ? "" : $" in namespace '{hint}'")}: add "
                    + "outbox.Reference<TManifest>(jobNamespace) for the manifest that declares it."
            );
        }
        if (jobs.GroupBy(j => (j.ManifestType, j.job.JobName)).FirstOrDefault(g => g.Count() > 1) is { } several)
        {
            throw new InvalidOperationException(
                $"{name}'s UseActaOutbox references job '{several.Key.JobName}' in several namespaces "
                    + $"({string.Join(", ", several.Select(j => j.NamespaceName))}): pick one with JobNamespace in the configure callback."
            );
        }
        foreach (var (jobNamespace, _, job) in jobs)
        {
            if (!job.InputPayloadFormat.IsNone && !Payloads.IsRegistered(job.InputPayloadFormat.Id))
            {
                throw new InvalidOperationException(
                    $"Job '{jobNamespace}/{job.JobName}' takes its input as '{job.InputPayloadFormat.Name}', and {name}'s "
                        + "UseActaOutbox writes only json and bytes inputs: stage it with AddToActaOutboxAsync on the save's "
                        + "transaction and a payload of your own."
                );
            }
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
