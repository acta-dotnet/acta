using Xunit;

namespace Acta.Verify.Tests;

public sealed class RuntimeHostTests
{
    [Fact]
    public async Task Registration_deploys_the_catalog_and_leaves_no_worker_and_no_recovery_pass_taken()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-verify-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await using var state = new OwnedProvider("sqlite", dir);
        try
        {
            await state.ProvisionAsync(Protocol.Plan("check", ["sqlite"], 1), false, ct);
            using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
            await using var db = await state.OpenAsync(ct);
            await using var command = db.CreateCommand();
            command.CommandText = $"""
                SELECT (SELECT COUNT(*) FROM {state.Table("definitions")} WHERE definition_name = 'work'),
                       (SELECT COUNT(*) FROM {state.Table("workers")}),
                       (SELECT COUNT(*) FROM {state.Table("namespaces")} WHERE recovery_due_at_utc IS NOT NULL)
                """;
            await using var setup = await command.ExecuteReaderAsync(ct);
            Assert.True(await setup.ReadAsync(ct));
            Assert.True(setup.GetInt64(0) > 0);
            Assert.Equal(0L, setup.GetInt64(1));
            Assert.Equal(0L, setup.GetInt64(2));
        }
        finally
        {
            await state.DropAsync(CancellationToken.None);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
