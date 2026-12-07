using Npgsql;

namespace Acta.Postgres;

/// <summary>
/// Process-wide reference-counted cache of <see cref="NpgsqlDataSource"/> instances keyed by effective connection
/// string so a primary ledger, peer ledger, and outbox source targeting one database share a single pool.
/// </summary>
internal static class PostgresDataSourceCache
{
    private const int DefaultMaxAutoPrepare = 64;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, SharedEntry> Entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Enables statement auto-prepare by default so hot routines skip parse and describe overhead. Callers behind a
    /// transaction pooler that disallows prepared statements keep control by passing <c>Max Auto Prepare=0</c>.
    /// </summary>
    internal static string ApplyAutoPrepareDefault(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize("Max Auto Prepare"))
        {
            return connectionString;
        }

        builder.MaxAutoPrepare = DefaultMaxAutoPrepare;
        return builder.ConnectionString;
    }

    internal static (string EffectiveKey, NpgsqlDataSource Source) Acquire(string connectionString)
    {
        var effective = ApplyAutoPrepareDefault(connectionString);
        lock (Gate)
        {
            if (!Entries.TryGetValue(effective, out var entry))
            {
                entry = new SharedEntry(effective);
                Entries.Add(effective, entry);
            }

            entry.RefCount++;
            return (effective, entry.Source);
        }
    }

    internal static void Release(IReadOnlyCollection<string> effectiveKeys)
    {
        var toDispose = Detach(effectiveKeys);
        foreach (var entry in toDispose)
        {
            entry.Dispose();
        }
    }

    internal static async ValueTask ReleaseAsync(IReadOnlyCollection<string> effectiveKeys)
    {
        var toDispose = Detach(effectiveKeys);
        foreach (var entry in toDispose)
        {
            await entry.DisposeAsync();
        }
    }

    private static List<SharedEntry> Detach(IReadOnlyCollection<string> effectiveKeys)
    {
        var toDispose = new List<SharedEntry>();
        lock (Gate)
        {
            foreach (var key in effectiveKeys)
            {
                if (!Entries.TryGetValue(key, out var entry))
                {
                    continue;
                }

                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    Entries.Remove(key);
                    toDispose.Add(entry);
                }
            }
        }
        return toDispose;
    }

    private sealed class SharedEntry(string effectiveConnectionString) : IDisposable, IAsyncDisposable
    {
        public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(effectiveConnectionString);

        public int RefCount;

        public void Dispose() => Source.Dispose();

        public ValueTask DisposeAsync() => Source.DisposeAsync();
    }
}
