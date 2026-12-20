using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Conformance;

/// <summary>
/// Synthetic positive- and negative-case coverage for the SQL-policy scanners. Feeds SQL directly
/// into each scanner's internal per-content method so a future regex change cannot silently turn a
/// scanner into a no-op and pass merely because the repository has no detected violations.
/// </summary>
public sealed class DialectLeakageAssertTests
{
    [Fact]
    public void Foreign_token_in_pg_dialect_fails() =>
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT NVARCHAR(64) FROM x;"));

    [Fact]
    public void Foreign_token_inside_a_string_literal_passes() =>
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT 'NVARCHAR(64)' AS x;"));

    [Fact]
    public void Foreign_token_inside_a_template_placeholder_passes() =>
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT {{decode:NVARCHAR:x}} AS y;"));

    [Fact]
    public void Clean_snippet_passes() => Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT 1;"));

    [Fact]
    public void Pg_integer_without_its_width_fails_and_int4_passes()
    {
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT count(*)::int FROM x;"));
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT count(*)::INT4, NULL::INT4[] FROM x;"));
    }

    [Fact]
    public void Pg_lock_key_hashed_by_the_server_fails() =>
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", "SELECT pg_advisory_xact_lock(hashtext('x'));"));

    [Theory]
    [InlineData("SELECT [order] FROM x;")]
    [InlineData("SELECT 1 FROM x ORDER BY [Group];")]
    [InlineData("SELECT 1 FROM dbo.[jobs];")]
    [InlineData("SELECT 1 FROM [a].[b];")]
    [InlineData("SELECT 1 FROM a.[b];")]
    [InlineData("SELECT ( [x] );")]
    public void Pg_bracket_quoted_name_fails(string sql) =>
        Assert.Contains("[bracket-quoted identifier]", Assert.Single(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", sql)));

    [Theory]
    [InlineData("v := v_lanes[v_i];")]
    [InlineData("v := p_job_ids[v_i];")]
    [InlineData("v := (SELECT a)[1];")]
    [InlineData("v := (f())[v_i];")]
    [InlineData("v := arr[1][v_j];")]
    [InlineData("v := NULL::VARCHAR[];")]
    [InlineData("v := ARRAY[]::INT4[];")]
    public void Pg_array_subscript_and_array_type_pass(string sql) =>
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", sql));

    // A body CockroachDB's PL/pgSQL refuses, then the same body in the form every server runs; the header names a column found.
    [Theory]
    [InlineData("BEGIN PERFORM 1 FROM x FOR SHARE; END;", "DECLARE v INT4; BEGIN SELECT 1 INTO v FROM x FOR SHARE; END;")]
    [InlineData(
        "DECLARE v INT4; BEGIN DELETE FROM x WHERE a = 1; GET DIAGNOSTICS v = ROW_COUNT; END;",
        "DECLARE v INT4; BEGIN DELETE FROM x WHERE a = 1 RETURNING 1 INTO v; END;"
    )]
    [InlineData(
        "#variable_conflict use_column\nBEGIN RETURN QUERY SELECT x.found FROM x; END;",
        "BEGIN RETURN QUERY SELECT x.found FROM x; END;"
    )]
    [InlineData(
        "BEGIN DELETE FROM x WHERE a = 1; IF NOT found THEN RETURN; END IF; END;",
        "DECLARE v INT4; BEGIN DELETE FROM x WHERE a = 1 RETURNING 1 INTO v; IF v IS NULL THEN RETURN; END IF; END;"
    )]
    [InlineData(
        "BEGIN CREATE TEMP TABLE IF NOT EXISTS s (a INT4) ON COMMIT DROP; INSERT INTO s SELECT x.a FROM x; END;",
        "DECLARE v INT4 []; BEGIN SELECT array_agg(x.a) INTO v FROM x; END;"
    )]
    [InlineData(
        "BEGIN CREATE LOCAL TEMPORARY TABLE s ON COMMIT DROP AS SELECT x.a FROM x; END;",
        "DECLARE v INT4 []; BEGIN SELECT array_agg(x.a) INTO v FROM x; END;"
    )]
    [InlineData("BEGIN TRUNCATE s; END;", "DECLARE v INT4 []; BEGIN v := ARRAY[]::INT4 []; END;")]
    [InlineData("BEGIN ANALYZE s; END;", "DECLARE v INT4 []; BEGIN SELECT array_agg(x.a) INTO v FROM x; END;")]
    [InlineData(
        "DECLARE r RECORD; BEGIN FOR r IN SELECT x.a FROM x ORDER BY x.a FOR UPDATE LOOP UPDATE y SET b = r.a WHERE y.a = r.a; END LOOP; END;",
        "DECLARE v INT4; BEGIN SELECT COUNT(*) INTO v FROM (SELECT x.a FROM x WHERE x.a = 1 FOR UPDATE) k; END;"
    )]
    [InlineData(
        "DECLARE r RECORD; BEGIN FOR r IN (WITH w AS (SELECT 1 AS a) SELECT w.a FROM w) LOOP RETURN; END LOOP; END;",
        "DECLARE v INT4 []; BEGIN WITH w AS (SELECT 1 AS a) SELECT array_agg(w.a) INTO v FROM w; END;"
    )]
    [InlineData(
        "DECLARE r RECORD; BEGIN FOR r IN EXECUTE 'SELECT 1' LOOP RETURN; END LOOP; END;",
        "DECLARE v INT4 []; BEGIN SELECT array_agg(x.a) INTO v FROM x; END;"
    )]
    [InlineData(
        "DECLARE r RECORD; BEGIN FOR r IN DELETE FROM x RETURNING x.a LOOP RETURN; END LOOP; END;",
        "DECLARE v INT4 []; BEGIN WITH d AS (DELETE FROM x RETURNING x.a) SELECT array_agg(d.a) INTO v FROM d; END;"
    )]
    public void Pg_plpgsql_cockroachdb_refuses_fails_and_its_common_form_passes(string refused, string common)
    {
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", Routine(refused)));
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", Routine(common)));
    }

    // Row locks and an integer loop are not the refused forms.
    [Theory]
    [InlineData("DECLARE v INT4; BEGIN SELECT 1 INTO v FROM x FOR NO KEY UPDATE; SELECT 1 INTO v FROM x FOR KEY SHARE; END;")]
    [InlineData("DECLARE v INT4; BEGIN FOR i IN 1..3 LOOP v := i; END LOOP; END;")]
    public void Pg_forms_beside_the_refused_ones_pass(string body) =>
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", Routine(body)));

    // A statement batch keeps no temp table either.
    [Fact]
    public void Pg_temp_table_in_a_statement_batch_fails() =>
        Assert.Equal(
            3,
            DialectLeakageAssert
                .ScanContent("pg", "Fake/Fake.sql", "CREATE TEMP TABLE _s (a INT4) ON COMMIT DROP;\nTRUNCATE _s;\nANALYZE _s;")
                .Count()
        );

    // A writing CTE without RETURNING, a nested subquery's parentheses inside it, then the same CTE returning a column.
    [Theory]
    [InlineData(
        "WITH u AS (UPDATE x SET a = 1 WHERE x.b IN (SELECT y.b FROM y)) SELECT 1;",
        "WITH u AS (UPDATE x SET a = 1 WHERE x.b IN (SELECT y.b FROM y) RETURNING 1) SELECT 1;"
    )]
    [InlineData(
        "WITH d AS (DELETE FROM x), k AS (SELECT 1) SELECT 1;",
        "WITH d AS (DELETE FROM x RETURNING x.a), k AS (SELECT 1) SELECT 1;"
    )]
    [InlineData(
        "WITH i AS MATERIALIZED (INSERT INTO x (a) SELECT (y.a + 1) FROM y) SELECT 1;",
        "WITH i AS MATERIALIZED (INSERT INTO x (a) SELECT (y.a + 1) FROM y RETURNING 1) SELECT 1;"
    )]
    [InlineData("WITH \"d\" AS MATERIALIZED(DELETE FROM x) SELECT 1;", "WITH \"d\" AS MATERIALIZED(DELETE FROM x RETURNING 1) SELECT 1;")]
    public void Pg_writing_cte_without_returning_fails_and_with_it_passes(string refused, string common)
    {
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", refused));
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", common));
    }

    // Locks on several rows that CockroachDB takes in another order than the sort, then the form it keeps.
    [Theory]
    [InlineData("SELECT FROM (SELECT x.a FROM x WHERE x.a IN (SELECT y.a FROM y) ORDER BY x.a FOR UPDATE OF x) k;")]
    [InlineData("SELECT FROM (SELECT x.a FROM x ORDER BY lower(x.b), x.a LIMIT 5 FOR SHARE) k;")]
    [InlineData(
        "SELECT FROM (SELECT DISTINCT y.a FROM y ORDER BY y.a) k CROSS JOIN LATERAL (SELECT 1 FROM x WHERE x.a = k.a FOR UPDATE OF x) l;"
    )]
    [InlineData(
        "SELECT FROM (SELECT y.a FROM y ORDER BY y.a) AS k (a) CROSS JOIN LATERAL (SELECT 1 FROM x WHERE x.a IN (SELECT k.a) FOR UPDATE) l;"
    )]
    public void Pg_lock_on_several_rows_in_a_sort_cockroachdb_drops_fails(string refused) =>
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", refused));

    // A sort inside the array, a lock that skips a held row and so never waits, and a sort in another statement.
    [Theory]
    [InlineData(
        "SELECT FROM unnest(ARRAY(SELECT DISTINCT y.a FROM y ORDER BY y.a)) AS k (a) CROSS JOIN LATERAL (SELECT 1 FROM x WHERE x.a = k.a FOR UPDATE OF x) l;"
    )]
    [InlineData("SELECT FROM (SELECT x.a FROM x ORDER BY x.a LIMIT 5 FOR UPDATE OF x SKIP LOCKED) k;")]
    [InlineData("SELECT x.a FROM x ORDER BY x.a;\nSELECT FROM (SELECT x.a FROM x WHERE x.a = 1 FOR UPDATE) k;")]
    public void Pg_lock_on_several_rows_in_an_order_every_server_keeps_passes(string common) =>
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", common));

    // A lanes row locked and never written, then the same lock with the write-back; a lock of another table that only
    // reads lanes needs none.
    [Theory]
    [InlineData(
        "SELECT FROM (SELECT l.lane_id FROM {{schema}}.lanes l WHERE l.lane_id = 1 FOR UPDATE) k;",
        "SELECT FROM (SELECT l.lane_id FROM {{schema}}.lanes l WHERE l.lane_id = 1 FOR UPDATE) k;\nUPDATE {{schema}}.lanes l SET last_position = l.last_position WHERE l.lane_id = 1;"
    )]
    [InlineData(
        "SELECT r.job_id FROM {{schema}}.jobs_state r JOIN {{schema}}.lanes l ON l.lane_id = r.lane_id FOR UPDATE OF r, l;",
        "SELECT r.job_id FROM {{schema}}.jobs_state r JOIN {{schema}}.lanes l ON l.lane_id = r.lane_id FOR UPDATE OF r;"
    )]
    public void Pg_lane_lock_without_a_write_fails_and_with_one_passes(string refused, string common)
    {
        Assert.NotEmpty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", refused));
        Assert.Empty(DialectLeakageAssert.ScanContent("pg", "Fake/Fake.sql", common));
    }

    private static string Routine(string body) => $"CREATE FUNCTION f() RETURNS TABLE (found INT4) LANGUAGE plpgsql AS $$\n{body}\n$$;";
}

public sealed class SqlStyleAssertTests
{
    [Fact]
    public void Tab_character_fails() => Assert.NotEmpty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "SELECT\t1;"));

    [Fact]
    public void Trailing_whitespace_fails() => Assert.NotEmpty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "SELECT 1; \nFROM x;"));

    [Fact]
    public void Lowercase_clause_keyword_fails() => Assert.NotEmpty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "select 1;"));

    [Fact]
    public void Lowercase_keyword_inside_a_string_passes() =>
        Assert.Empty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "SELECT 'select one from x';"));

    [Fact]
    public void Lowercase_keyword_inside_a_comment_passes() =>
        Assert.Empty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "-- select the winner\nSELECT 1;"));

    [Fact]
    public void Clean_uppercase_snippet_passes() =>
        Assert.Empty(SqlStyleAssert.ScanContent("Fake/Fake.sql", "SELECT 1\nFROM x\nWHERE a = 1;"));

    [Fact]
    public void Pg_lowercase_core_type_fails_and_uppercase_passes()
    {
        Assert.NotEmpty(SqlStyleAssert.ScanContent("Fake/Fake.pg.sql", "SELECT x::bigint, y::int4, NULL::timestamptz;", "pg"));
        Assert.Empty(SqlStyleAssert.ScanContent("Fake/Fake.pg.sql", "SELECT x::BIGINT, y::INT4, NULL::TIMESTAMPTZ;", "pg"));
    }
}

public sealed class UnsafeDmlAssertTests
{
    [Fact]
    public void Update_without_where_or_join_fails() =>
        Assert.NotEmpty(UnsafeDmlAssert.ScanContent("Fake/Fake.sql", "UPDATE x SET a = 1;"));

    [Fact]
    public void Update_with_where_passes() =>
        Assert.Empty(UnsafeDmlAssert.ScanContent("Fake/Fake.sql", "UPDATE x SET a = 1 WHERE id = 2;"));

    [Fact]
    public void Delete_without_where_fails() => Assert.NotEmpty(UnsafeDmlAssert.ScanContent("Fake/Fake.sql", "DELETE FROM x;"));

    [Fact]
    public void Comma_join_fails() =>
        Assert.NotEmpty(UnsafeDmlAssert.ScanContent("Fake/Fake.sql", "UPDATE x SET a = 1 FROM a, b WHERE x.id = a.id;"));

    [Fact]
    public void Explicit_join_passes() =>
        Assert.Empty(UnsafeDmlAssert.ScanContent("Fake/Fake.sql", "UPDATE t SET a = 1 FROM t JOIN u ON u.id = t.id;"));
}

public sealed class RoutineBodyParameterAssertTests
{
    private const string MssqlWithDeadParam = """
        CREATE PROCEDURE Foo
            @p_used INT,
            @p_dead INT
        AS
        BEGIN
            SELECT @p_used;
        END
        """;

    private const string MssqlAllUsed = """
        CREATE PROCEDURE Foo
            @p_used INT,
            @p_other INT
        AS
        BEGIN
            SELECT @p_used, @p_other;
        END
        """;

    private const string PgWithDeadParam = """
        CREATE FUNCTION foo(p_used int, p_dead int) RETURNS void AS $$
        BEGIN
            PERFORM p_used;
        END;
        $$ LANGUAGE plpgsql;
        """;

    private const string PgAllUsed = """
        CREATE FUNCTION foo(p_used int, p_other int) RETURNS void AS $$
        BEGIN
            PERFORM p_used + p_other;
        END;
        $$ LANGUAGE plpgsql;
        """;

    [Fact]
    public void Mssql_dead_param_fails() =>
        Assert.NotEmpty(RoutineBodyParameterAssert.ScanContent("mssql", "Fake.sql", MssqlWithDeadParam));

    [Fact]
    public void Mssql_all_used_passes() => Assert.Empty(RoutineBodyParameterAssert.ScanContent("mssql", "Fake.sql", MssqlAllUsed));

    [Fact]
    public void Pg_dead_param_fails() => Assert.NotEmpty(RoutineBodyParameterAssert.ScanContent("pg", "Fake.sql", PgWithDeadParam));

    [Fact]
    public void Pg_all_used_passes() => Assert.Empty(RoutineBodyParameterAssert.ScanContent("pg", "Fake.sql", PgAllUsed));

    [Fact]
    public void Pg_param_without_p_prefix_fails() =>
        Assert.NotEmpty(
            RoutineBodyParameterAssert.ScanContent(
                "pg",
                "Fake.sql",
                "CREATE FUNCTION foo(bad_name INT4) RETURNS VOID AS $$ BEGIN SELECT bad_name; END; $$ LANGUAGE plpgsql;"
            )
        );
}

public sealed class SqlCodePolicyAssertTests
{
    [Fact]
    public void Unannotated_persisted_code_comparison_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT 1 WHERE job_status_code = 30;"));

    [Fact]
    public void Unannotated_reversed_code_comparison_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT 1 WHERE 30 = job_status_code;"));

    [Fact]
    public void Unannotated_internal_discriminator_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT 1 WHERE @p_action IN (10, 20);"));

    [Fact]
    public void Symbolically_annotated_code_literals_pass() =>
        Assert.Empty(
            SqlCodePolicyAssert.ScanRequiredAnnotations(
                "Fake/Fake.sql",
                "SELECT 1 WHERE job_status_code IN (10 /* JobStatus.Ready */, 100 /* JobStatus.Succeeded */);"
            )
        );

    [Fact]
    public void Unannotated_transient_outcome_code_fails() =>
        Assert.NotEmpty(
            SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT CASE WHEN ready THEN 1 ELSE 2 END AS outcome_code;")
        );

    [Fact]
    public void Unannotated_direct_code_result_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT 1 AS outcome_code;"));

    [Fact]
    public void Unannotated_postgres_positional_code_result_fails() =>
        Assert.NotEmpty(
            SqlCodePolicyAssert.ScanRequiredAnnotations(
                "Fake.sql",
                "CREATE FUNCTION fake() RETURNS TABLE(out_action SMALLINT, out_status_code SMALLINT) LANGUAGE plpgsql AS $$ BEGIN RETURN QUERY SELECT 1::SMALLINT, 30::SMALLINT; END; $$;"
            )
        );

    [Fact]
    public void Unannotated_inserted_code_value_fails() =>
        Assert.NotEmpty(
            SqlCodePolicyAssert.ScanRequiredAnnotations(
                "Fake/Fake.sql",
                "INSERT INTO checkpoints (job_id, value_format_id, value) VALUES (1, 0, NULL);"
            )
        );

    [Fact]
    public void Unannotated_code_value_in_every_inserted_row_fails()
    {
        var failures = SqlCodePolicyAssert.ScanRequiredAnnotations(
            "Fake/Fake.sql",
            "INSERT INTO jobs_state (job_status_code) VALUES (10 /* JobStatus.Ready */), (100);"
        );

        Assert.Single(failures);
    }

    [Fact]
    public void Unannotated_code_value_after_sql_server_output_fails() =>
        Assert.NotEmpty(
            SqlCodePolicyAssert.ScanRequiredAnnotations(
                "Fake/Fake.sql",
                "INSERT INTO jobs_state (job_status_code) OUTPUT inserted.job_id INTO @ids VALUES (30);"
            )
        );

    [Fact]
    public void Case_failure_reports_the_numeric_literal_line()
    {
        var failure = Assert.Single(
            SqlCodePolicyAssert.ScanRequiredAnnotations(
                "Fake/Fake.sql",
                "SELECT CASE WHEN ready THEN\n    1\nELSE 2 /* WaitJobSignalOutcomeCode.ContinueSet */ END AS outcome_code;"
            )
        );

        Assert.StartsWith("Fake/Fake.sql:2:", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void Ordinary_numeric_limits_do_not_require_code_annotations() =>
        Assert.Empty(SqlCodePolicyAssert.ScanRequiredAnnotations("Fake/Fake.sql", "SELECT 1 WHERE batch_size = 1000;"));

    [Fact]
    public void Matching_type_member_annotation_passes() =>
        Assert.Empty(SqlCodePolicyAssert.ScanConstantAnnotations("Fake/Fake.sql", "SELECT 10 /* JobStatus.Ready */;"));

    [Fact]
    public void Legacy_code_kind_annotation_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanConstantAnnotations("Fake/Fake.sql", "SELECT 10 /* job-status:ready */;"));

    [Fact]
    public void Unknown_type_member_annotation_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanConstantAnnotations("Fake/Fake.sql", "SELECT 10 /* JobStatus.NoSuchThing */;"));

    [Fact]
    public void Incorrect_numeric_value_fails() =>
        Assert.NotEmpty(SqlCodePolicyAssert.ScanConstantAnnotations("Fake/Fake.sql", "SELECT 40 /* JobStatus.Ready */;"));
}

public sealed class SqlCollationCasingAndTableVarAssertTests
{
    [Fact]
    public void Lowercase_collation_fails_and_canonical_collations_pass()
    {
        Assert.NotEmpty(
            SqlCollationCasingAndTableVarAssert.ScanContent(
                "Fake/Fake.mssql.sql",
                "SELECT CAST(NULL AS VARCHAR(MAX)) COLLATE latin1_general_100_bin2_utf8;"
            )
        );
        Assert.Empty(
            SqlCollationCasingAndTableVarAssert.ScanContent(
                "Fake/Fake.mssql.sql",
                "SELECT a COLLATE Latin1_General_100_BIN2_UTF8, b COLLATE Latin1_General_100_BIN2, c COLLATE DATABASE_DEFAULT;"
            )
        );
    }

    [Fact]
    public void Table_var_case_exact_column_without_collation_fails_and_with_collation_passes()
    {
        const string missing = "DECLARE @rows TABLE (id BIGINT NOT NULL, correlation_key VARCHAR(64) NULL);";
        const string collated =
            "DECLARE @rows TABLE (id BIGINT NOT NULL, correlation_key VARCHAR(64) COLLATE Latin1_General_100_BIN2_UTF8 NULL);";
        Assert.NotEmpty(SqlCollationCasingAndTableVarAssert.ScanContent("Operations/Fake/Fake.mssql.sql", missing));
        Assert.Empty(SqlCollationCasingAndTableVarAssert.ScanContent("Operations/Fake/Fake.mssql.sql", collated));
    }
}

public sealed class MsSqlJobLockOrderAssertTests
{
    [Fact]
    public void Locking_jobs_state_join_jobs_requires_order_and_force_order_loop_join()
    {
        const string missingHint =
            "SELECT r.job_id FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK) INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id;";
        const string wrongOrder =
            "SELECT r.job_id FROM {{schema}}.jobs j INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK) ON r.job_id = j.job_id OPTION (FORCE ORDER, LOOP JOIN);";
        const string valid =
            "SELECT r.job_id FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK) INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id OPTION (FORCE ORDER, LOOP JOIN);";

        Assert.NotEmpty(MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", missingHint));
        Assert.NotEmpty(MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", wrongOrder));
        Assert.Empty(MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", valid));
    }

    [Fact]
    public void Execution_fenced_throw_requires_50012_and_applock_requires_51205()
    {
        Assert.NotEmpty(
            MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", "THROW 50009, 'ACTA:EXECUTION_FENCED:bad', 1;")
        );
        Assert.Empty(
            MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", "THROW 50012, 'ACTA:EXECUTION_FENCED:good', 1;")
        );
        Assert.NotEmpty(
            MsSqlJobLockOrderAssert.ScanContent(
                "Operations/Fake/Fake.mssql.sql",
                "EXEC @r = sp_getapplock @k, 'Exclusive', 'Transaction', -1; IF @r < 0 THROW 50000, 'nope', 1;"
            )
        );
        Assert.Empty(
            MsSqlJobLockOrderAssert.ScanContent(
                "Operations/Fake/Fake.mssql.sql",
                "EXEC @r = sp_getapplock @k, 'Exclusive', 'Transaction', -1; IF @r < 0 THROW 51205, 'ACTA:LOCK:nope', 1;"
            )
        );
    }

    [Theory]
    [InlineData("SELECT k.lock_key FROM {{schema}}.locks k WITH (UPDLOCK, HOLDLOCK) WHERE k.lock_key = @p_key;")]
    [InlineData("SELECT r.job_id FROM {{schema}}.jobs_state AS r WITH (FORCESEEK (pk_jobs_state (job_id)), SERIALIZABLE);")]
    public void A_range_lock_on_a_table_many_transactions_extend_fails(string sql) =>
        Assert.NotEmpty(MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", sql));

    [Theory]
    [InlineData("SELECT t.tenant_id FROM {{schema}}.tenants t WITH (HOLDLOCK, FORCESEEK (ux_tenants_name (tenant_name)));")]
    [InlineData("SELECT c.calendar_id FROM {{schema}}.calendars c WITH (UPDLOCK, HOLDLOCK) WHERE c.namespace_id = @ns;")]
    [InlineData("SELECT k.lock_key FROM {{schema}}.locks k WITH (UPDLOCK, ROWLOCK) WHERE k.lock_key = @p_key;")]
    public void A_range_lock_on_tenants_or_calendars_and_a_row_lock_anywhere_pass(string sql) =>
        Assert.Empty(MsSqlJobLockOrderAssert.ScanContent("Operations/Fake/Fake.mssql.sql", sql));
}

public sealed class PgJobRowLockAssertTests
{
    private const string Fake = "Operations/Fake/Fake.pg.sql";
    private const string Joined = "SELECT 1 FROM {{schema}}.jobs_state r JOIN {{schema}}.jobs j ON j.job_id = r.job_id";

    [Fact]
    public void A_row_lock_on_jobs_asks_no_key_update()
    {
        Assert.NotEmpty(PgJobRowLockAssert.ScanContent(Fake, "SELECT FROM (SELECT j.job_id FROM {{schema}}.jobs j FOR UPDATE) fake_lock;"));
        Assert.NotEmpty(PgJobRowLockAssert.ScanContent(Fake, $"{Joined} FOR UPDATE OF r, j SKIP LOCKED;"));
        Assert.Empty(PgJobRowLockAssert.ScanContent(Fake, "SELECT 1 FROM {{schema}}.jobs j FOR NO KEY UPDATE;"));
        Assert.Empty(PgJobRowLockAssert.ScanContent(Fake, $"{Joined} FOR UPDATE OF r;"));
    }

    [Fact]
    public void A_lock_clause_answers_for_its_own_select_only()
    {
        const string Subquery = "WHERE EXISTS (SELECT 1 FROM {{schema}}.jobs j WHERE j.job_id = r.job_id)";
        Assert.Empty(PgJobRowLockAssert.ScanContent(Fake, $"SELECT 1 FROM {{{{schema}}}}.jobs_state r {Subquery} FOR UPDATE;"));
        Assert.Empty(PgJobRowLockAssert.ScanContent(Fake, "SELECT 1 FROM {{schema}}.jobs j; SELECT 1 FROM {{schema}}.lanes l FOR UPDATE;"));
    }

    [Fact]
    public void The_retention_delete_keeps_its_lock() =>
        Assert.Empty(
            PgJobRowLockAssert.ScanContent(
                "Operations/Maintenance/PurgeExpiredJobs/PurgeExpiredJobs.pg.sql",
                $"{Joined} FOR UPDATE OF r, j;"
            )
        );
}

public sealed class PgLockAliasAndSetConfigAssertTests
{
    [Fact]
    public void Set_config_and_top_level_lock_alias_follow_stem_convention()
    {
        Assert.NotEmpty(
            PgLockAliasAndSetConfigAssert.ScanContent(
                "Operations/Jobs/PauseJob/PauseJob.pg.sql",
                "SELECT FROM set_config('acta.wrong_stem_flag', '1', true);"
            )
        );
        Assert.NotEmpty(
            PgLockAliasAndSetConfigAssert.ScanContent(
                "Operations/Jobs/PauseJob/PauseJob.pg.sql",
                "SELECT FROM (SELECT j.job_id FROM {{schema}}.jobs j FOR UPDATE) bad_lock;"
            )
        );
        Assert.Empty(
            PgLockAliasAndSetConfigAssert.ScanContent(
                "Operations/Jobs/PauseJob/PauseJob.pg.sql",
                "SELECT FROM set_config('acta.pause_job_flag', '1', true);\nSELECT FROM (SELECT j.job_id FROM {{schema}}.jobs j FOR UPDATE) pause_job_lock;"
            )
        );
    }
}
