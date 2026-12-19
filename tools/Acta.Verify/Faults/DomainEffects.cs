using System.Globalization;

namespace Acta.Verify;

/// <summary>
/// The table a database step's effect is a row of: in the ledger's own database, with no unique key, so an effect
/// stored twice shows as two rows.
/// </summary>
internal static class DomainEffects
{
    public static string Table(bool sqlite, string schema) => sqlite ? "main.verify_effects" : $"{schema}.verify_effects";

    public static async Task CreateAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var create = connection.CreateCommand();
        create.CommandText = $"CREATE TABLE {Table(state.Provider == "sqlite", state.Schema)}(business_key varchar(80) NOT NULL)";
        await create.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The committed rows of <paramref name="key"/>, read on a connection of the controller's own.</summary>
    public static async Task<long> CountAsync(OwnedProvider state, string key, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {Table(state.Provider == "sqlite", state.Schema)} WHERE business_key = @key";
        var parameter = count.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = key;
        count.Parameters.Add(parameter);
        return Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
