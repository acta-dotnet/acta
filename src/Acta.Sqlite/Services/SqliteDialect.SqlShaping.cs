using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;

namespace Acta.Sqlite;

internal sealed partial class SqliteDialect
{
    private const int MaxSectionCacheEntries = 256;

    private static readonly ConcurrentDictionary<(string Sql, string Name), string> SectionCache = new();

    /// <summary>The script without every <c>-- begin name</c> ... <c>-- end name</c> section.</summary>
    internal static string WithoutSection(string sql, string name)
    {
        var key = (sql, name);
        if (SectionCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var result = StripSection(sql, name);
        if (SectionCache.Count < MaxSectionCacheEntries)
        {
            SectionCache.TryAdd(key, result);
        }
        return result;
    }

    private static string StripSection(string sql, string name)
    {
        var begin = $"-- begin {name}";
        var end = $"-- end {name}";
        for (var start = sql.IndexOf(begin, StringComparison.Ordinal); start >= 0; start = sql.IndexOf(begin, StringComparison.Ordinal))
        {
            var stop = sql.IndexOf(end, start, StringComparison.Ordinal);
            if (stop < 0)
            {
                break;
            }
            sql = sql[..start] + sql[(stop + end.Length)..];
        }
        return sql;
    }

    /// <summary>
    /// The script with each <c>(@p IS NULL OR x)</c> made <c>(x)</c> when <c>@p</c> holds a value and <c>1</c> when it holds
    /// null, which is exact either way. Matching resumes where a fold was made, so a chain such as
    /// <c>(@a IS NULL OR @b IS NULL OR x)</c> folds whole. A catch-all whose parameter is not bound stays as written, so the
    /// driver still refuses the command instead of the filter quietly turning off.
    /// </summary>
    internal static string WithoutNullCatchAlls(string sql, DbParameterCollection parameters)
    {
        var head = NullCatchAllHead().Match(sql);
        while (head.Success)
        {
            var bound = parameters.IndexOf(head.Groups[1].Value);
            if (bound < 0)
            {
                head = head.NextMatch();
                continue;
            }

            var close = ClosingParenthesis(sql, head.Index);
            var filter = parameters[bound].Value is null or DBNull ? "1" : "(" + sql[(head.Index + head.Length)..close] + ")";
            sql = sql[..head.Index] + filter + sql[(close + 1)..];
            head = NullCatchAllHead().Match(sql, head.Index);
        }
        return sql;
    }

    /// <summary>
    /// The parenthesis that closes the one at <paramref name="open"/>, by depth alone: a parenthesis inside a literal or a
    /// comment within the body would fold to malformed SQL, which the driver refuses.
    /// </summary>
    private static int ClosingParenthesis(string sql, int open)
    {
        var depth = 0;
        for (var i = open; ; i++)
        {
            depth += sql[i] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return i;
            }
        }
    }

    // The keyset cursors spread their catch-all over lines, so any whitespace separates the words.
    [GeneratedRegex(@"\(\s*(@p_\w+)\s+IS\s+NULL\s+OR\s+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NullCatchAllHead();
}
