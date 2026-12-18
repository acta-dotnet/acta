using System.Text.RegularExpressions;
using Xunit;

namespace Acta.Tests.Conformance.Sql;

/// <summary>
/// Guards SQL Server lock-order and error-number invariants across operation SQL:
/// (1) locking reads joining <c>jobs_state</c> and <c>jobs</c> place <c>jobs_state</c> first and carry
/// <c>OPTION (FORCE ORDER, LOOP JOIN)</c> (docs/sql-internals.md, "Job lock order");
/// (2) every <c>ACTA:EXECUTION_FENCED:</c> <c>THROW</c> uses canonical error code <c>50012</c>;
/// (3) every <c>sp_getapplock</c> refusal <c>THROW</c> outside <c>AcquireSchemaLock</c> uses <c>51205</c>;
/// (4) a range lock, <c>HOLDLOCK</c> or <c>SERIALIZABLE</c>, stands only on <c>tenants</c> and <c>calendars</c>
/// (docs/sql-internals.md, "Deadlock prevention").
/// </summary>
public static partial class MsSqlJobLockOrderAssert
{
    private const string CanonicalFenceError = "50012";
    private const string CanonicalAppLockError = "51205";

    private static readonly (string Path, string Reason)[] LockOrderAllowlist =
    [
        (
            "Operations/Definitions/RetireDefinition/RetireDefinition.mssql.sql",
            "permanent slot lookup via ux_jobs_slot under exclusive schedule lock; permanent slots are never purged by retention"
        ),
        (
            "Operations/Execution/ClaimJob/ClaimJob.mssql.sql",
            "READPAST claim CTE locks jobs_state by pk_jobs_state before OUTPUT joins jobs"
        ),
        ("Operations/Execution/ClaimJobs/ClaimJobs.routine.mssql.sql", "READPAST claim seeks jobs_state before NOT EXISTS check on jobs"),
        (
            "Operations/Execution/ReclaimStuckJobs/ReclaimStuckJobs.routine.mssql.sql",
            "READPAST reclaim CTE locks Executing jobs_state rows before joining jobs"
        ),
    ];

    public static void AssertJobLockOrderAndErrorCodes(string dialectToken)
    {
        if (dialectToken != "mssql")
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
        var masked = SqlCommentPolicyAssert.MaskStringsAndComments(rawSql);

        // Rule 1: locking statement touching both jobs_state and jobs must lock jobs_state first with FORCE ORDER, LOOP JOIN.
        if (!Array.Exists(LockOrderAllowlist, a => a.Path == logicalPath))
        {
            var offset = 0;
            foreach (var stmt in masked.Split(';'))
            {
                if (UpdLock().IsMatch(stmt))
                {
                    var stateMatch = JobsStateRef().Match(stmt);
                    var jobsMatch = JobsRef().Match(stmt);
                    if (stateMatch.Success && jobsMatch.Success)
                    {
                        var line = LineOf(masked, offset + Math.Min(stateMatch.Index, jobsMatch.Index));
                        if (jobsMatch.Index < stateMatch.Index)
                        {
                            yield return $"{logicalPath}:{line}: SQL Server locking query references jobs before jobs_state (docs/sql-internals.md, Job lock order)";
                        }

                        if (!ForceOrderLoopJoin().IsMatch(stmt))
                        {
                            yield return $"{logicalPath}:{line}: SQL Server locking query joining jobs_state and jobs must declare OPTION (FORCE ORDER, LOOP JOIN)";
                        }
                    }
                }

                offset += stmt.Length + 1;
            }
        }

        // Rule 2: every ACTA:EXECUTION_FENCED: THROW uses canonical 50012.
        foreach (Match match in ExecutionFencedThrow().Matches(rawSql))
        {
            var code = match.Groups["code"].Value;
            if (!string.Equals(code, CanonicalFenceError, StringComparison.Ordinal))
            {
                var line = LineOf(rawSql, match.Index);
                yield return $"{logicalPath}:{line}: ACTA:EXECUTION_FENCED: THROW uses {code}; expected canonical {CanonicalFenceError}";
            }
        }

        // Rule 3: every sp_getapplock refusal THROW outside AcquireSchemaLock uses canonical 51205.
        if (logicalPath != "Operations/Schema/AcquireSchemaLock/AcquireSchemaLock.mssql.sql" && AppLockCall().IsMatch(masked))
        {
            foreach (Match match in AppLockFailureThrow().Matches(rawSql))
            {
                var code = match.Groups["code"].Value;
                if (!string.Equals(code, CanonicalAppLockError, StringComparison.Ordinal))
                {
                    var line = LineOf(rawSql, match.Index);
                    yield return $"{logicalPath}:{line}: sp_getapplock refusal THROW uses {code}; expected canonical {CanonicalAppLockError}";
                }
            }
        }

        // Rule 4: a range lock stands only on the tables operator verbs alone extend.
        foreach (Match match in RangeLockHint().Matches(masked))
        {
            if (match.Groups["table"].Value is not ("tenants" or "calendars"))
            {
                var line = LineOf(masked, match.Index);
                yield return $"{logicalPath}:{line}: range lock on {match.Groups["table"].Value}; HOLDLOCK and SERIALIZABLE stand only on tenants and calendars (docs/sql-internals.md, Deadlock prevention)";
            }
        }
    }

    private static int LineOf(string text, int index) => 1 + text.AsSpan(0, index).Count('\n');

    [GeneratedRegex(@"\bUPDLOCK\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UpdLock();

    [GeneratedRegex(@"\.jobs_state\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JobsStateRef();

    [GeneratedRegex(@"\.jobs\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JobsRef();

    [GeneratedRegex(@"OPTION\s*\([^)]*\bFORCE\s+ORDER\b[^)]*\bLOOP\s+JOIN\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForceOrderLoopJoin();

    [GeneratedRegex(@"\bTHROW\s+(?<code>\d+)\s*,\s*'[^']*ACTA:EXECUTION_FENCED:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExecutionFencedThrow();

    [GeneratedRegex(@"\bsp_getapplock\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppLockCall();

    [GeneratedRegex(
        @"\.(?<table>[a-z_]+)\b(?:\s+(?:AS\s+)?[a-z_][a-z0-9_]*)?\s+WITH\s*\((?:[^()]|\([^()]*(?:\([^()]*\))?[^()]*\))*\b(?:HOLDLOCK|SERIALIZABLE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex RangeLockHint();

    [GeneratedRegex(
        @"\bsp_getapplock\b[^;]*;\s*IF\s+@[A-Za-z0-9_]+\s*<\s*0\s*(?:BEGIN\s*)?THROW\s+(?<code>\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant
    )]
    private static partial Regex AppLockFailureThrow();
}
