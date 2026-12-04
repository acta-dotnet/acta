using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Test-support entry points into the Definitions group: registration through its handler (so the
/// descriptor-to-row policy, hash, and write gate run exactly as production) and the override write
/// through the facade (so canonicalization and rejection rules apply before the write).
/// </summary>
internal static class DefinitionTestOps
{
    /// <summary>The passes a registration here gets before its error stands.</summary>
    private const int RegistrationPasses = 5;

    /// <summary>Registers a manifest's jobs in <paramref name="namespaceId"/>, as the overload below registers a list.</summary>
    public static Task<IReadOnlyDictionary<string, int>> RegisterAsync<TManifest>(
        IServiceProvider services,
        int namespaceId,
        CancellationToken ct
    )
        where TManifest : IJobManifest => RegisterAsync(services, namespaceId, TManifest.Descriptors.Descriptors, ct);

    /// <summary>Registers <paramref name="descriptors"/> as <see cref="RegisterDefinitionsAsync"/> does, and answers each definition's id.</summary>
    public static async Task<IReadOnlyDictionary<string, int>> RegisterAsync(
        IServiceProvider services,
        int namespaceId,
        ImmutableArray<JobDescriptor> descriptors,
        CancellationToken ct
    ) => (await RegisterDefinitionsAsync(services, namespaceId, descriptors, ct)).DefinitionIds;

    /// <summary>
    /// Registers <paramref name="descriptors"/> through the handler a deploy runs, in passes: a registration that waited
    /// out its command timeout behind the other specs' registrations, or lost a race for the same new rows, runs again,
    /// and registering the same descriptors again changes nothing.
    /// </summary>
    public static async Task<RegisterDefinitionsResponse> RegisterDefinitionsAsync(
        IServiceProvider services,
        int namespaceId,
        ImmutableArray<JobDescriptor> descriptors,
        CancellationToken ct
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var stored = (
                    await services
                        .GetRequiredService<ListDefinitionContractsHandler>()
                        .HandleAsync(new ListDefinitionContractsQuery(namespaceId), ct)
                ).Contracts;
                return await services
                    .GetRequiredService<RegisterDefinitionsHandler>()
                    .HandleAsync(
                        new RegisterDefinitionsCommand(
                            namespaceId,
                            descriptors,
                            stored,
                            "test",
                            services.GetRequiredService<IOptions<JobsOptions>>().Value.Retention
                        ),
                        ct
                    );
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException && attempt < RegistrationPasses)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
        }
    }

    public static async Task<UpdateDefinitionOverridesResponse> UpdateOverridesAsync(
        IServiceProvider services,
        string jobNamespace,
        string jobName,
        long expectedVersion,
        DefinitionPolicyOverrides overrides,
        string? actor,
        string? reasonMessage,
        CancellationToken ct
    ) =>
        await services
            .GetRequiredService<IJobs>()
            .As(actor)
            .Definitions.UpdateOverridesAsync(jobNamespace, jobName, expectedVersion, overrides, reasonMessage, ct);

    /// <summary>
    /// A retire's first transaction alone, as a retire stopped before its first pass leaves it: the definition Retired,
    /// its permanent job inert, and its parked jobs still parked.
    /// </summary>
    public static async Task<ControlAction> RetireWithoutPassesAsync(
        IServiceProvider services,
        string jobNamespace,
        string jobName,
        string? actor,
        string? reasonMessage,
        CancellationToken ct
    )
    {
        var definition = (await services.GetRequiredService<IJobs>().Definitions.GetAsync(jobNamespace, jobName, ct))!;
        var row = await services
            .GetRequiredService<RetireDefinitionHandler>()
            .FlipAsync(
                definition.DefinitionId,
                new RetireDefinitionCommand(jobNamespace, jobName, definition.Version, reasonMessage, actor),
                ct
            );
        return row.Action.ToControlAction();
    }
}
