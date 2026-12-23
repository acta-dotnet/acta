using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>Registers the one durable provider an Acta service collection may have.</summary>
internal static class ActaProviderRegistration
{
    /// <summary>
    /// Registers the selected provider: its info, validated options, dialect, session, SQL catalog, and bootstrap.
    /// Each provider package's <c>Use{Provider}</c> is this call with its own types. The type parameters keep the
    /// constructors the container activates through them; without the annotations Native AOT trims those constructors
    /// and the host fails to start.
    /// </summary>
    public static IActaBuilder Use<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialect,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBootstrap
    >(IActaBuilder builder, DbProvider provider, Action<SqlProviderOptions> configure)
        where TDialect : class, ISqlDialect
        where TBootstrap : SchemaBootstrap
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        EnsureSameVersion(typeof(TDialect).Assembly);
        Register<TDialect, TBootstrap>(builder.Services, provider, configure);
        return builder;
    }

    /// <summary>
    /// Selects the provider of a peer ledger: each provider package's <c>Use{Provider}</c> on <see cref="ILedgerBuilder"/>
    /// is this call with its own types. The registration runs when the peer's container is built, with the host's
    /// provider options at hand.
    /// </summary>
    public static ILedgerBuilder UsePeer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialect,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBootstrap
    >(ILedgerBuilder ledger, DbProvider provider, string connectionString, string? schema)
        where TDialect : class, ISqlDialect
        where TBootstrap : SchemaBootstrap
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        EnsureSameVersion(typeof(TDialect).Assembly);
        if (schema is not null)
        {
            SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));
        }

        var peer = (LedgerBuilder)ledger;
        if (peer.Provider is not null)
        {
            throw new InvalidOperationException(
                $"Ledger '{peer.Name}' already has a provider. Select exactly one inside its AddLedger callback."
            );
        }

        // Each option is set by name: a host never names, describes or migrates a peer, so those stay at their defaults.
        peer.Provider = (services, host) => Register<TDialect, TBootstrap>(services, provider, o =>
            {
                o.ConnectionString = connectionString;
                o.Schema = schema ?? o.Schema;
                o.Advanced.CommandTimeout = host.Advanced.CommandTimeout;
                o.Advanced.DeadlockRetryAttempts = host.Advanced.DeadlockRetryAttempts;
            });
        return ledger;
    }

    private static void Register<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialect,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBootstrap
    >(IServiceCollection services, DbProvider provider, Action<SqlProviderOptions> configure)
        where TDialect : class, ISqlDialect
        where TBootstrap : SchemaBootstrap
    {
        Add(services, new SelectedProvider(provider));
        services.Configure(configure);
        // The one place the configured ledger name, display name and description take their stored form; the validator
        // checks that form.
        services.PostConfigure<SqlProviderOptions>(static o =>
        {
            o.LedgerName = o.LedgerName?.Trim().ToLowerInvariant();
            o.DisplayName = o.DisplayName?.Trim();
            o.Description = o.Description?.Trim();
        });
        services.AddOptions<SqlProviderOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SqlProviderOptions>, SqlProviderOptionsValidator>());
        services.AddSingleton(static sp => sp.GetRequiredService<IOptions<SqlProviderOptions>>().Value);
        services.AddSingleton<TDialect>();
        services.AddSingleton<ISqlDialect>(static sp => sp.GetRequiredService<TDialect>());
        services.AddSingleton(static sp => new SqlResourceCatalog(
            sp.GetRequiredService<ISqlDialect>().ProviderAssembly,
            sp.GetRequiredService<ISqlDialect>().DialectToken,
            sp.GetRequiredService<SqlProviderOptions>().Schema
        ));
        // GetService, not GetRequiredService: a bare host may register no logging at all, and the
        // session falls back to the null logger rather than failing to resolve.
        services.AddSingleton(static sp => new DbSession(
            sp.GetRequiredService<SqlProviderOptions>(),
            sp.GetRequiredService<ISqlDialect>(),
            sp.GetRequiredService<SqlResourceCatalog>(),
            sp.GetService<ILogger<DbSession>>(),
            sp.GetRequiredService<LedgerRegistry>(),
            sp.GetService<PeerLedgerCheck>()
        ));
        services.AddSingleton<IDbSession>(static sp => sp.GetRequiredService<DbSession>());
        // One instance behind both: the worker host runs it at startup, and jobs migrate applies through it.
        services.AddSingleton<SchemaBootstrap, TBootstrap>();
        services.AddSingleton<IProviderBootstrap>(static sp => sp.GetRequiredService<SchemaBootstrap>());
    }

    public static void Add(IServiceCollection services, SelectedProvider provider)
    {
        var existing = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(SelectedProvider));
        if (existing is not null)
        {
            var existingName = Describe(existing);
            var requestedName = provider.Provider.ToString();
            var action = string.Equals(existingName, requestedName, StringComparison.Ordinal)
                ? $"register '{requestedName}' again"
                : $"register '{requestedName}'";
            throw new InvalidOperationException(
                $"Acta durable provider '{existingName}' is already registered; cannot {action}. Configure exactly one durable provider per service collection."
            );
        }

        services.AddSingleton(provider);
    }

    public static IReadOnlyList<string> FindAll(IServiceCollection services) =>
        services.Where(descriptor => descriptor.ServiceType == typeof(SelectedProvider)).Select(Describe).ToArray();

    private static string Describe(ServiceDescriptor descriptor) =>
        descriptor.ImplementationInstance is SelectedProvider info ? info.Provider.ToString() : "unknown";

    /// <summary>
    /// Refuses a provider package of another release than the engine's, where a ledger, a peer or an outbox source
    /// selects it. A provider holds the SQL the engine runs and calls its internals, so the two work only as the pair
    /// released together, and a project that upgrades one package alone gets the other's old one.
    /// </summary>
    internal static void EnsureSameVersion(Assembly provider)
    {
        var engine = typeof(ActaProviderRegistration).Assembly;
        var theirs = ReleaseOf(WorkerRuntimeInitializer.InformationalVersionOf(provider));
        var ours = ReleaseOf(WorkerRuntimeInitializer.InformationalVersionOf(engine));
        if (theirs is not null && ours is not null && theirs != ours)
        {
            throw new InvalidOperationException(
                $"{provider.GetName().Name} {theirs} cannot run with {engine.GetName().Name} {ours}: reference the same version of every Acta package."
            );
        }
    }

    /// <summary>
    /// The release an informational version names, <c>1.0.2</c> of <c>1.0.2-preview.17+commit</c>, or null when it names
    /// none. The label and the commit are left out: two builds of one checkout differ in them once a commit came between.
    /// </summary>
    internal static string? ReleaseOf(string? informationalVersion) =>
        informationalVersion?.Split('-', '+')[0] is { Length: > 0 } release ? release : null;
}

/// <summary>
/// Validates <see cref="SqlProviderOptions"/> at host startup (paired with <c>ValidateOnStart</c>). Mirrors
/// <c>JobsOptionsValidator</c>'s aggregate-and-report shape.
/// </summary>
internal sealed class SqlProviderOptionsValidator : IValidateOptions<SqlProviderOptions>
{
    public ValidateOptionsResult Validate(string? name, SqlProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        const string prefix = nameof(SqlProviderOptions);

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            failures.Add($"{prefix}.ConnectionString must not be blank.");
        }

        if (
            string.IsNullOrEmpty(options.Schema)
            || options.Schema.Length > SqlIdentifierSyntax.BareIdentifierMaxLength
            || !SqlIdentifierSyntax.IsBareIdentifier(options.Schema)
        )
        {
            failures.Add(
                $"{prefix}.Schema must be a bare SQL identifier (`[a-z][a-z0-9_]*`) no longer than {SqlIdentifierSyntax.BareIdentifierMaxLength} characters."
            );
        }

        if (options.LedgerName is { } ledgerName && !NameSyntax.IsLedgerName(ledgerName))
        {
            failures.Add(
                $"{prefix}.LedgerName '{ledgerName}' is not a ledger name: a letter, then at most 15 letters, digits, or hyphens, the last not a hyphen, stored lowercase (`[a-z](?:[a-z0-9-]{{0,14}}[a-z0-9])?`)."
            );
        }

        Fits(options.DisplayName, nameof(options.DisplayName), ActaSchema.Ledger.DisplayName.Size);
        Fits(options.Description, nameof(options.Description), ActaSchema.Ledger.Description.Size);

        if (options.Advanced.DeadlockRetryAttempts is < 1 or > SqlProviderAdvancedOptions.MaxDeadlockRetryAttempts)
        {
            failures.Add(
                $"{prefix}.Advanced.DeadlockRetryAttempts must be between 1 and {SqlProviderAdvancedOptions.MaxDeadlockRetryAttempts}: set 1 to disable retry."
            );
        }

        if (options.Advanced.CommandTimeout <= TimeSpan.Zero)
        {
            failures.Add(
                $"{prefix}.Advanced.CommandTimeout must be > 0: 0 is ADO.NET's infinite-timeout sentinel, which conflicts with the lease model."
            );
        }
        else if (options.Advanced.CommandTimeout.TotalSeconds > int.MaxValue)
        {
            failures.Add($"{prefix}.Advanced.CommandTimeout must not exceed {int.MaxValue} seconds, the ADO.NET command-timeout limit.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);

        // Text a deploy writes to the ledgers row fits its column on every provider, SQLite's unsized one included.
        void Fits(string? value, string option, int? size)
        {
            if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > size))
            {
                failures.Add($"{prefix}.{option} must be non-whitespace and at most {size} characters ({value.Length} given).");
            }
        }
    }
}
