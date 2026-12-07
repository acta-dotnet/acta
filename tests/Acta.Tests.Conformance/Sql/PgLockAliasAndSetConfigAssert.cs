using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Acta.Tests.Conformance.Sql;

/// <summary>
/// Enforces the PostgreSQL batch conventions from CONTRIBUTING.md: every <c>set_config('acta.*')</c> or
/// <c>current_setting('acta.*')</c> key uses the <c>acta.&lt;snake_stem&gt;_*</c> prefix, and every top-level
/// lock-only <c>SELECT FROM (... FOR UPDATE|SHARE ...) &lt;alias&gt;</c> uses <c>&lt;snake_stem&gt;_lock</c>.
/// </summary>
public static partial class PgLockAliasAndSetConfigAssert
{
    public static void AssertLockAliasesAndSetConfig(string dialectToken)
    {
        if (dialectToken != "pg")
        {
            return;
        }

        var failures = new List<string>();
        foreach (var (logicalPath, rawSql) in ProviderSqlResources.Enumerate(dialectToken))
        {
            failures.AddRange(ScanContent(logicalPath, rawSql));
        }

        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("\n", failures));
        }
    }

    /// <summary>
    /// Per-content scan exposed internally for synthetic unit tests.
    /// </summary>
    internal static IEnumerable<string> ScanContent(string logicalPath, string rawSql)
    {
        var stem = ProviderSqlResources.Stem(logicalPath);
        var snakeStem = ToSnakeCase(stem);
        var expectedSettingPrefix = $"acta.{snakeStem}_";
        var expectedLockAlias = $"{snakeStem}_lock";

        foreach (Match match in ActaSetting().Matches(rawSql))
        {
            var key = match.Groups["key"].Value;
            if (!key.StartsWith(expectedSettingPrefix, StringComparison.Ordinal))
            {
                var line = LineOf(rawSql, match.Index);
                yield return $"{logicalPath}:{line}: setting '{key}' must start with '{expectedSettingPrefix}'";
            }
        }

        var masked = SqlCommentPolicyAssert.MaskStringsAndComments(rawSql);
        var offset = 0;
        foreach (var statement in masked.Split(';'))
        {
            var trimmed = statement.TrimStart();
            var leadingOffset = offset + (statement.Length - trimmed.Length);
            var lockStmt = TopLevelLockSelect().Match(trimmed);
            if (lockStmt.Success)
            {
                var alias = lockStmt.Groups["alias"].Value;
                if (!string.Equals(alias, expectedLockAlias, StringComparison.Ordinal))
                {
                    var line = LineOf(masked, leadingOffset + lockStmt.Groups["alias"].Index);
                    yield return $"{logicalPath}:{line}: lock-only statement alias '{alias}' must be '{expectedLockAlias}'";
                }
            }

            offset += statement.Length + 1;
        }
    }

    private static string ToSnakeCase(string stem)
    {
        var sb = new StringBuilder(stem.Length + 8);
        for (var i = 0; i < stem.Length; i++)
        {
            var c = stem[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLower(c, CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static int LineOf(string text, int index) => 1 + text.AsSpan(0, index).Count('\n');

    [GeneratedRegex(
        @"\b(?:set_config|current_setting)\s*\(\s*'(?<key>acta\.[^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ActaSetting();

    [GeneratedRegex(
        @"^SELECT\s+FROM\s*\((?>(?:[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!)))\)\s+(?:AS\s+)?(?<alias>[a-z_][a-z0-9_]*)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant
    )]
    private static partial Regex TopLevelLockSelect();
}
