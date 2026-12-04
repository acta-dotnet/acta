using Microsoft.Extensions.DependencyInjection;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Fixture-driven facade over the shared <c>acta_test</c> schema bootstrap. Delegates to the
/// provider's <see cref="IConformanceFixture.CreateSchemaAsync"/> (which is itself one-shot per
/// process via the provider-specific <c>Lazy&lt;Task&gt;</c>) so the schema is bootstrapped lazily,
/// reused across tests, and never torn down by the harness - only by an explicit
/// <c>DatabaseSetup.ResetActaTestSchema</c> run.
/// </summary>
public static class ActaSharedDatabase
{
    private static readonly SemaphoreSlim s_ledgerGate = new(1, 1);

    private static Task? s_ledger;

    /// <summary>
    /// Ensure the shared <c>acta_test</c> schema exists with the baseline applied, the framework
    /// namespace row present, and its ledger registered. Idempotent and process-wide cached.
    /// </summary>
    public static async ValueTask<IIntegrationSchema> EnsureReadyAsync(IConformanceFixture fixture)
    {
        var schema = await fixture.CreateSchemaAsync();
        if (Volatile.Read(ref s_ledger) is { IsCompletedSuccessfully: true })
        {
            return schema;
        }

        await s_ledgerGate.WaitAsync();
        try
        {
            // Only a registration that succeeded is kept, so the next test tries again.
            s_ledger = s_ledger is { IsCompletedSuccessfully: true } ? s_ledger : RegisterLedgerAsync(fixture, schema.SchemaName);
            await s_ledger;
        }
        finally
        {
            s_ledgerGate.Release();
        }

        return schema;
    }

    /// <summary>
    /// Registers an unnamed ledger in <paramref name="schemaName"/> as a deploy does, so the deploys of parallel tests find
    /// the row and never queue on the first-insert lock.
    /// </summary>
    internal static async Task RegisterLedgerAsync(IConformanceFixture fixture, string schemaName)
    {
        var services = new ServiceCollection();
        services.UseActa(j => fixture.ApplyProvider(j, schemaName));
        await using var provider = services.BuildServiceProvider();
        var ledger = provider.GetRequiredService<LedgerOperations>();
        await provider
            .GetRequiredService<IDbSession>()
            .RunInTransactionAsync(
                (transaction, ct) =>
                    ledger.RegisterLedgerAsync(
                        new(transaction, LedgerRef.New(), LedgerName: null, DisplayName: null, Description: null),
                        ct
                    ),
                static _ => true,
                CancellationToken.None
            );
    }
}
