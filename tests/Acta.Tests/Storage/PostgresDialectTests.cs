using Acta.Postgres;
using Npgsql;
using Xunit;

namespace Acta.Tests.Storage;

public sealed class PostgresDialectTests
{
    [Fact]
    public void ApplyConnectionDefaults_enables_auto_prepare_when_unset_and_respects_explicit_zero()
    {
        var defaulted = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres")
        );
        Assert.Equal(64, defaulted.MaxAutoPrepare);

        var disabled = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;Max Auto Prepare=0")
        );
        Assert.Equal(0, disabled.MaxAutoPrepare);

        var disabledAlias = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;MaxAutoPrepare=0")
        );
        Assert.Equal(0, disabledAlias.MaxAutoPrepare);

        var custom = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;Max Auto Prepare=16")
        );
        Assert.Equal(16, custom.MaxAutoPrepare);
    }

    [Fact]
    public void ApplyConnectionDefaults_turns_off_the_close_reset_when_unset_and_respects_an_explicit_value()
    {
        var defaulted = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;Max Auto Prepare=0")
        );
        Assert.True(defaulted.NoResetOnClose);
        Assert.Equal(0, defaulted.MaxAutoPrepare);

        var kept = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;No Reset On Close=false")
        );
        Assert.False(kept.NoResetOnClose);
        Assert.Equal(64, kept.MaxAutoPrepare);

        var keptAlias = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;NoResetOnClose=false")
        );
        Assert.False(keptAlias.NoResetOnClose);
    }

    [Fact]
    public void ApplyConnectionDefaults_waits_30_seconds_for_a_connection_when_unset_and_respects_an_explicit_value()
    {
        var defaulted = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults(
                "Host=localhost;Database=acta_test;Username=postgres;Max Auto Prepare=0;No Reset On Close=true"
            )
        );
        Assert.Equal(30, defaulted.Timeout);

        var kept = new NpgsqlConnectionStringBuilder(
            PostgresDialect.ApplyConnectionDefaults("Host=localhost;Database=acta_test;Username=postgres;Timeout=5")
        );
        Assert.Equal(5, kept.Timeout);
    }

    [Fact]
    public void CreateConnection_applies_auto_prepare_default_and_respects_explicit_zero()
    {
        var dialect = new PostgresDialect();
        using var defaulted = (NpgsqlConnection)dialect.CreateConnection("Host=localhost;Database=acta_test;Username=postgres");
        Assert.Equal(64, new NpgsqlConnectionStringBuilder(defaulted.ConnectionString).MaxAutoPrepare);
        Assert.True(new NpgsqlConnectionStringBuilder(defaulted.ConnectionString).NoResetOnClose);

        using var disabled = (NpgsqlConnection)
            dialect.CreateConnection("Host=localhost;Database=acta_test;Username=postgres;Max Auto Prepare=0");
        Assert.Equal(0, new NpgsqlConnectionStringBuilder(disabled.ConnectionString).MaxAutoPrepare);
    }

    [Fact]
    public void CreateConnection_with_empty_connection_string_returns_unopened_connection()
    {
        var dialect = new PostgresDialect();
        using var conn = dialect.CreateConnection(string.Empty);
        using var cmd = conn.CreateCommand();

        Assert.IsType<NpgsqlConnection>(conn);
        Assert.IsType<NpgsqlCommand>(cmd);
    }

    [Fact]
    public void ConfigureRoutineCommand_caches_command_text_and_respects_parameter_shape()
    {
        var dialect = new PostgresDialect();
        using var cmd1 = new NpgsqlCommand();
        cmd1.Parameters.AddWithValue("@p_a", 1);
        cmd1.Parameters.AddWithValue("@p_b", 2);
        dialect.ConfigureRoutineCommand(cmd1, "acta", "claim_jobs");

        using var cmd2 = new NpgsqlCommand();
        cmd2.Parameters.AddWithValue("@p_a", 3);
        cmd2.Parameters.AddWithValue("@p_b", 4);
        dialect.ConfigureRoutineCommand(cmd2, "acta", "claim_jobs");

        Assert.Equal("SELECT * FROM acta.claim_jobs(@p_a, @p_b)", cmd1.CommandText);
        Assert.Same(cmd1.CommandText, cmd2.CommandText);

        using var cmd3 = new NpgsqlCommand();
        cmd3.Parameters.AddWithValue("@p_a", 1);
        cmd3.Parameters.AddWithValue("@p_c", 2);
        dialect.ConfigureRoutineCommand(cmd3, "acta", "claim_jobs");
        Assert.Equal("SELECT * FROM acta.claim_jobs(@p_a, @p_c)", cmd3.CommandText);
    }

    [Fact]
    public void BindEnqueueJobs_sets_p_plain_only_when_every_row_is_plain()
    {
        var dialect = new PostgresDialect();
        var plainRow = new JobEnqueueValues("ns", "job", JobPayload.None);
        var keyedRow = plainRow with { IdempotencyKey = "k1" };
        var lanedRow = plainRow with { Lane = "lane-1" };
        var tenantRow = plainRow with { TenantName = "t1" };
        var childRow = plainRow with { ParentJobId = 42 };
        var taggedRow = plainRow with { Tags = [new TagInput("env", "prod")] };

        Assert.True(BindAndReadPlain(dialect, [plainRow, plainRow]));
        Assert.False(BindAndReadPlain(dialect, [plainRow, keyedRow]));
        Assert.False(BindAndReadPlain(dialect, [plainRow, lanedRow]));
        Assert.False(BindAndReadPlain(dialect, [plainRow, tenantRow]));
        Assert.False(BindAndReadPlain(dialect, [plainRow, childRow]));
        Assert.False(BindAndReadPlain(dialect, [plainRow, taggedRow]));
    }

    [Fact]
    public void BindHeldLeases_and_BindCompleteExecutions_bind_all_arrays_without_linq()
    {
        var dialect = new PostgresDialect();
        using var leaseCmd = new NpgsqlCommand();
        var token = Guid.NewGuid();
        dialect.BindHeldLeases(leaseCmd, [(10L, 2L), (20L, 3L)], [new LockToken(LockKindCode.Concurrency, "k", 0, token)]);

        Assert.Equal([10L, 20L], Assert.IsType<long[]>(leaseCmd.Parameters["@p_job_ids"].Value));
        Assert.Equal([2L, 3L], Assert.IsType<long[]>(leaseCmd.Parameters["@p_execution_numbers"].Value));
        Assert.Equal([token], Assert.IsType<Guid[]>(leaseCmd.Parameters["@p_hold_tokens"].Value));

        using var emptyLeaseCmd = new NpgsqlCommand();
        dialect.BindHeldLeases(emptyLeaseCmd, [], []);
        Assert.Same(Array.Empty<long>(), emptyLeaseCmd.Parameters["@p_job_ids"].Value);
        Assert.Same(Array.Empty<string>(), emptyLeaseCmd.Parameters["@p_lock_keys"].Value);

        using var completeCmd = new NpgsqlCommand();
        var completion = new CompleteExecutionsValues(
            JobId: 99,
            ExecutionNumber: 1,
            Succeeded: true,
            ResultFormatId: JobPayloadFormat.None.Id,
            Result: ReadOnlyMemory<byte>.Empty,
            EventCode: EventCode.JobExecutionSucceeded,
            Reason: null,
            EventMessage: null,
            DurationMs: 5,
            WaitMs: 1,
            FailureCount: 0,
            RetentionSeconds: 60
        );
        dialect.BindCompleteExecutions(completeCmd, new CompleteExecutionsCommand(WorkerId: 7, [completion]), "acta");
        Assert.Equal([99L], Assert.IsType<long[]>(completeCmd.Parameters["@p_job_ids"].Value));
        Assert.True((bool)completeCmd.Parameters["@p_plain"].Value!);
    }

    private static bool BindAndReadPlain(PostgresDialect dialect, IReadOnlyList<JobEnqueueValues> rows)
    {
        using var cmd = new NpgsqlCommand();
        var refs = rows.Select(_ => Guid.NewGuid()).ToArray();
        dialect.BindEnqueueJobs(cmd, rows, refs, "acta");
        return (bool)cmd.Parameters["@p_plain"].Value!;
    }
}
