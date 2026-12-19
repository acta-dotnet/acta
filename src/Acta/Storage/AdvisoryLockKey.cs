using System.Globalization;
using System.Text;

namespace Acta;

/// <summary>
/// The number a PostgreSQL advisory lock takes for a key: 32-bit FNV-1a over the key's UTF-8 bytes, read as a signed INT4.
/// Two published constants and the bytes decide it, never a runtime or a server, so every process and every compatible
/// server agree on it for good. The server's own <c>hashtext</c> is neither portable nor promised stable.
/// </summary>
internal static class AdvisoryLockKey
{
    /// <summary>The key's number, the width of either argument of the two-key lock.</summary>
    public static int Of(string key)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(key))
        {
            hash = unchecked((hash ^ b) * 16777619u);
        }

        return unchecked((int)hash);
    }

    /// <summary>The first key of every schedule lock in <paramref name="schema"/>; the namespace id is the second.</summary>
    public static int Schedules(string schema) => Of(schema + ".schedules");

    /// <summary>The first key of every claim lock in <paramref name="schema"/>; the namespace id is the second.</summary>
    public static int Claims(string schema) => Of(schema + ".claims");

    /// <summary>
    /// <paramref name="sql"/> with <c>{{schedules_lock_key}}</c> and <c>{{calendars_lock_key}}</c> written as the numbers of
    /// <paramref name="schema"/>, cast to INT4: the two-key lock takes two INT4, and CockroachDB reads a bare literal as 64 bits.
    /// </summary>
    public static string Render(string sql, string schema) =>
        sql.Contains("_lock_key}}", StringComparison.Ordinal)
            ? sql.Replace("{{schedules_lock_key}}", Literal(Schedules(schema)), StringComparison.Ordinal)
                .Replace("{{calendars_lock_key}}", Literal(Of(schema + ".calendars")), StringComparison.Ordinal)
            : sql;

    private static string Literal(int key) => string.Create(CultureInfo.InvariantCulture, $"CAST({key} AS INT4)");
}
