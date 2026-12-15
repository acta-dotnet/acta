using System.Text.RegularExpressions;
using Xunit;

namespace Acta.Tests.Conformance.Sql;

/// <summary>
/// Guards that a dialect's operation SQL never leaks another provider's syntax (a pg file with T-SQL's
/// <c>TOP</c>/bracket-quoting, an mssql file with pg's <c>::</c> cast or <c>RETURNING</c>, etc.). Runs
/// per dialect against <see cref="ProviderSqlResources.Enumerate"/>.
/// </summary>
public static partial class DialectLeakageAssert
{
    // {{schema}}/{{now}}/{{decode:kind:expr}} are template placeholders substituted at render time
    // (see SqlResolver.Render); ProviderSqlResources reads the raw, unsubstituted text, so they must be
    // blanked before token scanning or a decode-kind name could theoretically collide with a token.
    private static readonly Regex TemplateToken = MyRegex();

    private const string RowLock = @"\bFOR\s+(NO\s+KEY\s+UPDATE|UPDATE|KEY\s+SHARE|SHARE)\b";

    // Text of one statement up to the next row lock or the parenthesis that closes the one it starts in.
    private const string Balanced = @"(?>(?!" + RowLock + @")[^();]|\((?<d>)|\)(?<-d>))*(?(d)(?!))";

    private static readonly (string Token, Regex Pattern)[] PgBanned =
    [
        ("NVARCHAR", Word("NVARCHAR")),
        ("DATEADD", Word("DATEADD")),
        ("GETUTCDATE", Word("GETUTCDATE")),
        ("TOP", Top()),
        ("ISNULL(", new(@"\bISNULL\s*\(", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("[bracket-quoted identifier]", BracketIdentifier()),
        ("OUTPUT INSERTED", new(@"\bOUTPUT\s+INSERTED\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("HOLDLOCK", Word("HOLDLOCK")),
        ("READPAST", Word("READPAST")),
        // Valid PostgreSQL, but another width on compatible servers (CONTRIBUTING.md, "SQL style").
        ("INTEGER (write INT4)", Word("INTEGER")),
        ("INT (write INT4)", Word("INT")),
        // CockroachDB has none, and PostgreSQL promises no value: a lock key is numbered in C# (AdvisoryLockKey).
        ("hashtext (number the lock key in C#)", Word("hashtext")),
        // CockroachDB's PL/pgSQL has none of these (CONTRIBUTING.md, "SQL style").
        ("PERFORM (SELECT ... INTO, or count a locking subquery)", Word("PERFORM")),
        ("GET DIAGNOSTICS (RETURNING ... INTO)", new(@"\bGET\s+DIAGNOSTICS\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("#variable_conflict (qualify the column)", new(@"#variable_conflict\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("FOUND (test the INTO target)", BodyWord("FOUND")),
        // Neither runs a temp table in a batch's transaction (CONTRIBUTING.md, "SQL style").
        (
            "CREATE TEMP TABLE (carry the rows in arrays or a setting)",
            new(@"\bCREATE\s+((LOCAL|GLOBAL)\s+)?TEMP(ORARY)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        ("TRUNCATE (carry the rows in arrays or a setting)", Word("TRUNCATE")),
        ("ANALYZE (carry the rows in arrays or a setting)", new(@"\bANALY[SZ]E\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        // CockroachDB refuses a writing CTE that returns no column: the body, parentheses balanced, holds no RETURNING.
        (
            "writing CTE without RETURNING (RETURNING 1)",
            new(
                @"(\b\w+\s+|""[^""]+""\s*)AS\s*(NOT\s+)?(MATERIALIZED\s*)?\(\s*(INSERT|UPDATE|DELETE)\b(?>(?!\bRETURNING\b)[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!))\)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            )
        ),
        // CockroachDB sorts neither form's locks (docs/sql-internals.md, "Locks on several rows"): a lock in the sorted SELECT
        // itself, unless it skips locked rows and so never waits, and a lock per row of a sorted subquery.
        (
            "ORDER BY ... FOR UPDATE (lock from unnest(ARRAY(... ORDER BY ...)), one row a probe)",
            new(
                @"\bORDER\s+BY\b" + Balanced + RowLock + @"(?!(\s+OF\s+\w+(\s*,\s*\w+)*)?\s+SKIP\s+LOCKED\b)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            )
        ),
        (
            "lock per row of a sorted subquery (lock from unnest(ARRAY(... ORDER BY ...)), one row a probe)",
            new(
                @"\bORDER\s+BY\b" + Balanced + @"\)\s*(AS\s+)?\w+\s*(\([^()]*\)\s*)?CROSS\s+JOIN\s+LATERAL\s*\(" + Balanced + RowLock,
                RegexOptions.Compiled | RegexOptions.IgnoreCase
            )
        ),
        (
            "FOR ... IN query loop (aggregate the rows into arrays)",
            Body(@"\bFOR\s+\w+(\s*,\s*\w+)*\s+IN\b[(\s]*(SELECT|WITH|VALUES|TABLE|EXECUTE|INSERT|UPDATE|DELETE)\b")
        ),
    ];

    private static readonly (string Token, Regex Pattern)[] MssqlBanned =
    [
        ("LIMIT n", new(@"\bLIMIT\s+\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("ILIKE", Word("ILIKE")),
        ("make_interval", Word("make_interval")),
        ("unnest", Word("unnest")),
        ("ON CONFLICT", new(@"\bON\s+CONFLICT\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("RETURNING", Word("RETURNING")),
        ("::", new(@"::", RegexOptions.Compiled)),
        ("now()", new(@"\bnow\s*\(", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
    ];

    private static readonly (string Token, Regex Pattern)[] SqliteBanned =
    [
        ("NVARCHAR", Word("NVARCHAR")),
        ("DATEADD", Word("DATEADD")),
        ("make_interval", Word("make_interval")),
        ("unnest", Word("unnest")),
        ("TOP", Top()),
        ("OUTPUT INSERTED", new(@"\bOUTPUT\s+INSERTED\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("HOLDLOCK", Word("HOLDLOCK")),
    ];

    // A holder writes the row it locked (docs/sql-internals.md, "A read after a lock"): a PostgreSQL file that locks a
    // lanes row writes one too.
    private const string LaneLockToken = "a lanes row locked and never written (write last_position back)";
    private static readonly Regex LaneAlias = new(@"\.lanes\s+(?:AS\s+)?(?<alias>\w+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ForUpdate = new(
        @"\bFOR\s+(?:NO\s+KEY\s+)?UPDATE\b(?:\s+OF\s+(?<of>\w+(?:\s*,\s*\w+)*))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );
    private static readonly Regex LaneWrite = new(
        @"\b(?:UPDATE|DELETE\s+FROM)\s+\.lanes\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    /// <summary>Verified-deliberate exceptions: (logical path, token, one-line reason).</summary>
    private static readonly (string Path, string Token, string Reason)[] Allowlist =
    [
        ("Operations/Jobs/ReprioritizeJob/ReprioritizeJob.pg.sql", LaneLockToken, "it changes only a priority, which no waiter reads"),
    ];

    public static void AssertNoForeignDialectTokens(string dialectToken)
    {
        var failures = new List<string>();
        foreach (var (logicalPath, rawSql) in ProviderSqlResources.Enumerate(dialectToken, includeViews: true))
        {
            failures.AddRange(ScanContent(dialectToken, logicalPath, rawSql));
        }

        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("\n", failures));
        }
    }

    /// <summary>
    /// Per-content scan, factored out of <see cref="AssertNoForeignDialectTokens"/> and exposed
    /// internally (InternalsVisibleTo → Acta.Tests) so unit tests can feed synthetic SQL directly and
    /// prove the scanner actually fails, without reading the source tree.
    /// </summary>
    internal static IEnumerable<string> ScanContent(string dialectToken, string logicalPath, string rawSql)
    {
        var banned = dialectToken switch
        {
            "pg" => PgBanned,
            "mssql" => MssqlBanned,
            "sqlite" => SqliteBanned,
            _ => throw new InvalidOperationException($"No banned-token table for dialect '{dialectToken}'."),
        };

        var masked = SqlCommentPolicyAssert.MaskStringsAndComments(rawSql);
        var scanText = TemplateToken.Replace(masked, static m => new string(' ', m.Length));

        foreach (var (token, pattern) in banned)
        {
            var match = pattern.Match(scanText);
            if (!match.Success)
            {
                continue;
            }

            if (Array.Exists(Allowlist, a => a.Path == logicalPath && a.Token == token))
            {
                continue;
            }

            yield return $"{logicalPath}:{LineOf(scanText, match.Index)}: foreign-dialect token '{token}' (matched '{match.Value}') is not valid {dialectToken} SQL";
        }

        if (
            dialectToken == "pg"
            && FirstLaneLock(scanText) is { } lockAt
            && !LaneWrite.IsMatch(scanText)
            && !Array.Exists(Allowlist, a => a.Path == logicalPath && a.Token == LaneLockToken)
        )
        {
            yield return $"{logicalPath}:{LineOf(scanText, lockAt)}: {LaneLockToken}";
        }
    }

    private static int LineOf(string text, int index) => 1 + text.AsSpan(0, index).Count('\n');

    // The offset of the first lanes row a statement locks: FOR UPDATE with no OF list, or one naming the lanes alias.
    private static int? FirstLaneLock(string sql)
    {
        var start = 0;
        foreach (var statement in sql.Split(';'))
        {
            foreach (Match forUpdate in ForUpdate.Matches(statement))
            {
                var of = forUpdate.Groups["of"].Value;
                foreach (Match lane in LaneAlias.Matches(statement))
                {
                    if (of.Length == 0 || Regex.IsMatch(of, $@"\b{Regex.Escape(lane.Groups["alias"].Value)}\b", RegexOptions.IgnoreCase))
                    {
                        return start + lane.Index;
                    }
                }
            }

            start += statement.Length + 1;
        }

        return null;
    }

    private static Regex Word(string keyword) => new($@"\b{Regex.Escape(keyword)}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // An unqualified word in a routine's body, where it can be a PL/pgSQL variable. The header before the body may
    // declare a result column of that name.
    private static Regex BodyWord(string word) => Body($@"(?<!\.)\b{Regex.Escape(word)}\b");

    // A match between two $$ quotes, a routine's body.
    private static Regex Body(string pattern) =>
        new(
            $@"(?:{pattern})(?<=\$\$(?:(?!\$\$).)*)(?=(?:(?!\$\$).)*\$\$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
        );

    // TOP\s+\d | TOP\s*\( per the plan's forbidden-token table.
    private static Regex Top() => new(@"\bTOP\s*(\(|\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // A bracketed name ([order], dbo.[jobs], [a].[b]) is T-SQL quoting and never belongs in pg SQL. An array subscript
    // (lanes[v_i], arr[1][v_j]) follows a name, ")" or "]" with no space, as a T-SQL name never does; VARCHAR[] is empty.
    private static Regex BracketIdentifier() => new(@"(?<![A-Za-z0-9_)\]])\[[A-Za-z_][A-Za-z0-9_]*\]", RegexOptions.Compiled);

    [GeneratedRegex(@"\{\{[^}]*\}\}", RegexOptions.Compiled)]
    private static partial Regex MyRegex();
}
