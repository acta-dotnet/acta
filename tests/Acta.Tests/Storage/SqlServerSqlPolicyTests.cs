using Acta.SqlServer;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Offline static SQL policy checks for SQL Server embedded SQL resources so style, comment,
/// parameter, dialect-leakage, code-annotation, and guarded-DML gates run without a live server.
/// </summary>
public sealed class SqlServerSqlPolicyTests
{
    [Fact]
    public void Mssql_operation_sql_has_no_long_comment_blocks() =>
        SqlCommentPolicyAssert.AssertOperationSqlHasNoLongCommentBlocks("Acta.SqlServer.");

    [Fact]
    public void Mssql_code_literals_are_symbolic_and_match_code_values() => SqlCodePolicyAssert.AssertAllCodeConstantsAreValid("mssql");

    [Fact]
    public void Mssql_every_at_token_carries_the_p_prefix_or_is_declared() =>
        SqlParameterCoverage.AssertParameterPrefix(typeof(SqlServerActaExtensions).Assembly, "Acta.SqlServer.Sql.");

    [Fact]
    public void Mssql_has_no_foreign_dialect_tokens() => DialectLeakageAssert.AssertNoForeignDialectTokens("mssql");

    [Fact]
    public void Mssql_update_and_delete_statements_are_guarded() => UnsafeDmlAssert.AssertGuardedDml("mssql");

    [Fact]
    public void Mssql_declared_routine_params_are_used_in_the_body() => RoutineBodyParameterAssert.AssertDeclaredParamsUsed("mssql");

    [Fact]
    public void Mssql_sql_files_meet_the_style_floor() => SqlStyleAssert.AssertStyle("mssql");

    [Fact]
    public void Mssql_collations_and_case_exact_table_variables_use_canonical_casing() =>
        SqlCollationCasingAndTableVarAssert.AssertCollationAndTableVars("mssql");

    [Fact]
    public void Mssql_job_lock_order_and_canonical_error_codes_hold() => MsSqlJobLockOrderAssert.AssertJobLockOrderAndErrorCodes("mssql");

    [Fact]
    public void Pg_sql_files_meet_the_style_floor_and_lock_conventions()
    {
        SqlStyleAssert.AssertStyle("pg");
        PgLockAliasAndSetConfigAssert.AssertLockAliasesAndSetConfig("pg");
        PgJobRowLockAssert.AssertJobRowLocksPassKeyChecks();
        RoutineBodyParameterAssert.AssertDeclaredParamsUsed("pg");
    }

    [Fact]
    public void Sqlite_sql_files_meet_the_style_and_parameter_prefix_conventions()
    {
        SqlStyleAssert.AssertStyle("sqlite");
        SqlParameterCoverage.AssertParameterPrefix(typeof(Acta.Sqlite.SqliteActaExtensions).Assembly, "Acta.Sqlite.Sql.");
    }
}
