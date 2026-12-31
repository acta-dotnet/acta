using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Runtime;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Unit tests for the boundary of <c>DbSession</c>'s transient-retry region. The retry covers open,
/// begin, bind, and execute; commit and teardown sit outside it. A transient raised once the batch has
/// landed must therefore surface rather than replay the batch against rows it already changed - the
/// shape that turned a committed <c>record_job_step</c> into a spurious lost CAS. A statement batch's
/// transaction block commits inside the retry instead, as the server's own commit of the batch does.
/// Driven through fake ADO.NET objects because no real provider lets a commit be made to fail on demand.
/// </summary>
public class DbSessionRetryRegionTests
{
    private sealed class TransientException : Exception { }

    private sealed class LostConnectionException : Exception { }

    private static readonly StoreCommand Command = new("RecordJobStep");
    private static readonly StoreCommand InlineCommand = new("ClaimOutbox");

    private static DbSession NewSession(ISqlDialect dialect, int retryAttempts = 5, ILogger<DbSession>? log = null) =>
        new(
            new SqlProviderOptions
            {
                ConnectionString = "Data Source=:memory:",
                Schema = "acta",
                Advanced = { DeadlockRetryAttempts = retryAttempts },
            },
            dialect,
            ProviderSqlResources.Catalog("pg", "acta"),
            log
        );

    [Fact]
    public async Task Resource_dispatch_is_independent_of_session_transaction_ownership()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { OwnsWriteTransaction = false };
        var session = NewSession(dialect);
        var ct = TestContext.Current.CancellationToken;

        await session.ExecuteAsync(InlineCommand, static _ => { }, ct);
        Assert.Equal(new[] { "open", "execute", "conn-dispose" }, log);
        Assert.Equal(0, dialect.RoutineCalls);
        Assert.Contains("acta_outbox", dialect.LastCommand!.CommandText);
        Assert.Null(dialect.LastCommand.Transaction);

        log.Clear();
        await session.ExecuteAsync(Command, static _ => { }, ct);
        Assert.Equal(new[] { "open", "execute", "conn-dispose" }, log);
        Assert.Equal(1, dialect.RoutineCalls);
        Assert.Null(dialect.LastCommand!.Transaction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Client_failures_are_not_retried_even_if_their_type_matches_a_database_conflict(bool failMapper)
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { OwnsWriteTransaction = false };
        var session = NewSession(dialect);
        await Assert.ThrowsAsync<TransientException>(() =>
            session.ExecuteAsync(
                Command,
                _ =>
                {
                    if (!failMapper)
                    {
                        throw new TransientException();
                    }
                },
                (DbDataReader _) => failMapper ? throw new TransientException() : 0,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(failMapper ? 1 : 0, dialect.Executions);
        Assert.Equal(1, log.Count(e => e == "open"));
        Assert.Equal(0, dialect.Commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Successful_execution_is_not_replayed_when_command_or_reader_disposal_fails(bool failReader)
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            FailReaderDispose = failReader,
            FailCommandDispose = !failReader,
        };
        await Assert.ThrowsAsync<TransientException>(() =>
            NewSession(dialect).ExecuteAsync(Command, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, dialect.Executions);
        Assert.Equal(1, log.Count(e => e == "conn-dispose"));
    }

    [Fact]
    public async Task Server_abort_after_business_rows_retries_without_client_transaction_commands()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { OwnsWriteTransaction = false, FailTrailingWhile = attempt => attempt == 1 };
        var rows = await NewSession(dialect)
            .ExecuteAsync(Command, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 7 }, rows);
        Assert.Equal(2, dialect.Executions);
        Assert.Equal(0, dialect.Transactions);
        Assert.Equal(0, dialect.Commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inline_execution_retries_but_commit_does_not(bool failCommit)
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailExecuteWhile = attempt => !failCommit && attempt == 1, FailCommitWhile = _ => failCommit };
        var work = NewSession(dialect).ExecuteAsync(InlineCommand, static _ => { }, TestContext.Current.CancellationToken);
        if (failCommit)
        {
            await Assert.ThrowsAsync<TransientException>(() => work);
        }
        else
        {
            await work;
        }
        Assert.Equal(failCommit ? 1 : 2, dialect.Executions);
        Assert.Equal(1, dialect.Commits);
        Assert.Equal(failCommit ? 1 : 2, log.Count(e => e == "tx-dispose"));
    }

    [Fact]
    public async Task Inline_reader_drains_trailing_results_without_mapping_their_shape()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log);
        var rows = await NewSession(dialect)
            .ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 7 }, rows);
        Assert.True(log.IndexOf("reader-drained") < log.IndexOf("commit"));
    }

    [Fact]
    public async Task Failure_after_business_rows_rolls_back_before_replaying_on_a_fresh_connection()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailTrailingWhile = attempt => attempt == 1 };
        var rows = await NewSession(dialect)
            .ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 7 }, rows);
        Assert.Equal(2, dialect.Executions);
        Assert.Equal(1, dialect.Commits);
        Assert.True(log.IndexOf("tx-dispose") < log.LastIndexOf("open"));
    }

    [Fact]
    public async Task Caller_owned_inline_failure_does_not_retry_or_finalize_the_transaction()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailTrailingWhile = static _ => true, OpensInlineTransaction = true };
        var session = NewSession(dialect);
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await session.OpenConnectionAsync(ct);
        await using var transaction = dialect.BeginOwnedWriteTransaction(connection);
        log.Clear();

        await Assert.ThrowsAsync<TransientException>(() =>
            session.ExecuteInTransactionAsync(transaction!, InlineCommand, static _ => { }, static r => r.GetInt32(0), ct)
        );
        Assert.Equal(1, dialect.Executions);
        Assert.Equal(0, dialect.Commits);
        Assert.Equal(new[] { "execute" }, log);
        Assert.Same(transaction, dialect.LastCommand!.Transaction);
    }

    [Fact]
    public async Task Commit_and_teardown_run_once_after_the_batch_executes()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log);
        var ct = TestContext.Current.CancellationToken;

        await NewSession(dialect).ExecuteAsync(Command, static _ => { }, ct);

        Assert.Equal(new[] { "open", "begin", "execute", "commit", "tx-dispose", "conn-dispose" }, log);
    }

    [Fact]
    public async Task Transient_during_execution_replays_the_batch_on_a_fresh_connection()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailExecuteWhile = attempt => attempt == 1 };
        var ct = TestContext.Current.CancellationToken;

        await NewSession(dialect).ExecuteAsync(Command, static _ => { }, ct);

        // The failed attempt is torn down transaction-first before the retry opens again: a retry that
        // began while the previous transaction was still alive would deadlock against its own write lock.
        Assert.Equal(
            new[] { "open", "begin", "tx-dispose", "conn-dispose", "open", "begin", "execute", "commit", "tx-dispose", "conn-dispose" },
            log
        );
        Assert.Equal(2, dialect.Executions);
        Assert.Equal(1, dialect.Commits);
    }

    [Fact]
    public async Task Transient_during_commit_surfaces_without_replaying_the_batch()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailCommitWhile = static _ => true };
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TransientException>(() => NewSession(dialect).ExecuteAsync(Command, static _ => { }, ct));

        // One execution, and the connection is still released: the caller's own budget owns recovery,
        // and it must not be handed a leaked connection along with the failure.
        Assert.Equal(1, dialect.Executions);
        Assert.Equal(new[] { "open", "begin", "execute", "commit-failed", "tx-dispose", "conn-dispose" }, log);
    }

    [Fact]
    public async Task Transient_during_execution_still_exhausts_the_attempt_budget()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailExecuteWhile = static _ => true };
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<TransientException>(() =>
            NewSession(dialect, retryAttempts: 3).ExecuteAsync(Command, static _ => { }, ct)
        );

        Assert.Equal(3, dialect.Executions);
        Assert.Equal(0, dialect.Commits);
        Assert.Equal(3, log.Count(entry => entry == "conn-dispose"));
    }

    [Fact]
    public async Task Teardown_that_fails_still_releases_the_connection_and_keeps_the_original_transient()
    {
        var log = new List<string>();
        // The first attempt fails mid-execute AND its rollback then fails too - a transaction disposed
        // on a connection the database has already aborted is the likeliest thing in teardown to throw.
        var dialect = new FakeDialect(log)
        {
            FailExecuteWhile = static attempt => attempt == 1,
            FailTransactionDisposeWhile = static ordinal => ordinal == 1,
        };
        var ct = TestContext.Current.CancellationToken;

        await NewSession(dialect).ExecuteAsync(Command, static _ => { }, ct);

        // The connection is released despite the throwing rollback, and the retry still happens: it is
        // the original transient that reaches DeadlockRetry's filter, not the dispose failure, which is
        // not transient and would have abandoned the attempt.
        Assert.Equal(
            new[]
            {
                "open",
                "begin",
                "tx-dispose-failed",
                "conn-dispose",
                "open",
                "begin",
                "execute",
                "commit",
                "tx-dispose",
                "conn-dispose",
            },
            log
        );
        Assert.Equal(2, dialect.Executions);
        Assert.Equal(1, dialect.Commits);
    }

    // The teardown's warning is a log line like any other: a sink that throws on it must not take the original
    // transient's place, or DeadlockRetry abandons a retry that would have succeeded.
    [Fact]
    public async Task Teardown_that_fails_still_retries_when_the_log_sink_throws()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log)
        {
            FailExecuteWhile = static attempt => attempt == 1,
            FailTransactionDisposeWhile = static ordinal => ordinal == 1,
        };
        using var logging = new LoggerFactory([new ThrowingLoggerProvider()]);

        await NewSession(dialect, log: logging.CreateLogger<DbSession>())
            .ExecuteAsync(Command, static _ => { }, TestContext.Current.CancellationToken);

        Assert.Equal(2, dialect.Executions);
        Assert.Equal(1, dialect.Commits);
    }

    [Fact]
    public async Task Teardown_that_fails_does_not_replace_the_exception_the_caller_sees()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log) { FailExecuteWhile = static _ => true, FailTransactionDisposeWhile = static _ => true };
        var ct = TestContext.Current.CancellationToken;

        // Once the budget is spent it is still the statement's failure that surfaces; a caller reading
        // the exception to decide what to do must not be handed a rollback's complaint instead.
        await Assert.ThrowsAsync<TransientException>(() =>
            NewSession(dialect, retryAttempts: 2).ExecuteAsync(Command, static _ => { }, ct)
        );

        Assert.Equal(2, dialect.Executions);
        Assert.Equal(2, log.Count(entry => entry == "conn-dispose"));
    }

    [Fact]
    public async Task Statements_that_select_no_column_are_passed_over_to_the_answer()
    {
        var dialect = new FakeDialect([]) { OwnsWriteTransaction = false, LockStatements = 3 };
        var rows = await NewSession(dialect)
            .ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);

        Assert.Equal(new[] { 7 }, rows);
        Assert.Equal(1, dialect.Executions);
    }

    [Fact]
    public async Task An_empty_answer_after_a_lock_stays_empty_rather_than_taking_the_trailing_result()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            LockStatements = 1,
            EmptyAnswer = true,
        };
        var rows = await NewSession(dialect)
            .ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task A_conflict_at_the_commit_of_a_statement_batch_block_runs_the_batch_again()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransaction = true,
            FailCommitWhile = static commit => commit == 1,
        };
        var rows = await NewSession(dialect)
            .ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), TestContext.Current.CancellationToken);

        Assert.Equal(new[] { 7 }, rows);
        Assert.Equal(
            new[]
            {
                "open",
                "begin-block",
                "execute",
                "reader-drained",
                "commit-failed",
                "tx-dispose",
                "conn-dispose",
                "open",
                "begin-block",
                "execute",
                "reader-drained",
                "commit",
                "tx-dispose",
                "conn-dispose",
            },
            log
        );
    }

    [Fact]
    public async Task A_connection_lost_at_the_commit_of_a_statement_batch_block_is_never_replayed()
    {
        var log = new List<string>();
        var dialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransaction = true,
            LoseConnectionAtCommit = true,
        };
        await Assert.ThrowsAsync<LostConnectionException>(() =>
            NewSession(dialect).ExecuteAsync(InlineCommand, static _ => { }, TestContext.Current.CancellationToken)
        );
        Assert.Equal(new[] { "open", "begin-block", "execute", "commit-failed", "tx-dispose", "conn-dispose" }, log);
    }

    [Fact]
    public async Task A_routine_call_and_a_session_write_transaction_open_no_statement_batch_block()
    {
        var log = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        await NewSession(new FakeDialect(log) { OwnsWriteTransaction = false, OpensInlineTransaction = true })
            .ExecuteAsync(Command, static _ => { }, ct);
        Assert.Equal(new[] { "open", "execute", "conn-dispose" }, log);

        log.Clear();
        await NewSession(new FakeDialect(log) { OpensInlineTransaction = true }).ExecuteAsync(InlineCommand, static _ => { }, ct);
        Assert.Equal(new[] { "open", "begin", "execute", "commit", "tx-dispose", "conn-dispose" }, log);
    }

    [Fact]
    public async Task Split_inline_batch_runs_each_statement_in_a_retried_block_and_single_statement_opens_none()
    {
        var log = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        var dialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransactionOnlyWhenMultiStatement = true,
            SplitsInlineStatements = true,
            // Statement 2 of attempt 1 fails transiently; the whole block rolls back and replays from statement 1.
            FailExecuteWhile = n => n == 2,
        };

        await NewSession(dialect).ExecuteAsync(InlineCommand, static _ => { }, ct);
        Assert.Equal(
            new[]
            {
                "open",
                "begin-block",
                "execute",
                "tx-dispose",
                "conn-dispose",
                "open",
                "begin-block",
                "execute",
                "execute",
                "commit",
                "tx-dispose",
                "conn-dispose",
            },
            log
        );

        log.Clear();
        var singleDialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransactionOnlyWhenMultiStatement = true,
            SplitsInlineStatements = true,
        };
        await NewSession(singleDialect).ExecuteAsync(new StoreCommand("MarkDeadWorkers"), static _ => { }, ct);
        Assert.Equal(new[] { "open", "execute", "conn-dispose" }, log);
    }

    [Fact]
    public async Task Split_inline_reader_picks_primary_or_last_column_result_and_splits_in_caller_transaction()
    {
        var ct = TestContext.Current.CancellationToken;

        // ResultSetIsLast = false: leading zero-column statement skipped, first column-bearing statement mapped.
        var log = new List<string>();
        var firstDialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransactionOnlyWhenMultiStatement = true,
            SplitsInlineStatements = true,
            SplitResultForExecution = n => n == 1 ? (0, 0) : (1, 42),
        };
        var firstRows = await NewSession(firstDialect).ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), ct);
        Assert.Equal(new[] { 42 }, firstRows);
        Assert.Equal(2, firstDialect.Executions);

        // ResultSetIsLast = true (OutboxSourceDialect): takes the last column-bearing statement's rows.
        log.Clear();
        var lastDialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransactionOnlyWhenMultiStatement = true,
            SplitsInlineStatements = true,
            ResultSetIsLastFlag = true,
            SplitResultForExecution = n => n == 1 ? (1, 11) : (1, 22),
        };
        var lastRows = await NewSession(lastDialect).ExecuteAsync(InlineCommand, static _ => { }, static r => r.GetInt32(0), ct);
        Assert.Equal(new[] { 22 }, lastRows);
        Assert.Equal(2, lastDialect.Executions);

        // ExecuteInTransactionAsync: splits inside the caller's transaction without opening or committing one.
        log.Clear();
        var callerDialect = new FakeDialect(log)
        {
            OwnsWriteTransaction = false,
            OpensInlineTransactionOnlyWhenMultiStatement = true,
            SplitsInlineStatements = true,
            SplitResultForExecution = n => n == 1 ? (0, 0) : (1, 99),
        };
        await using var conn = new FakeConnection(callerDialect, log);
        await conn.OpenAsync(ct);
        await using var callerTx = new FakeTransaction(callerDialect, conn, log, 1);
        var callerRows = await NewSession(callerDialect)
            .ExecuteInTransactionAsync(callerTx, InlineCommand, static _ => { }, static r => r.GetInt32(0), ct);
        Assert.Equal(new[] { 99 }, callerRows);
        Assert.Equal(2, callerDialect.Executions);
        Assert.DoesNotContain("begin-block", log);
        Assert.DoesNotContain("commit", log);
    }

    [Fact(DisplayName = "VerifyOwnedConnectionAsync runs once per session on success and never caches a failure")]
    public async Task Verify_owned_connection_runs_once_per_session_and_does_not_cache_failures()
    {
        var ct = TestContext.Current.CancellationToken;
        var log = new List<string>();
        var okDialect = new FakeDialect(log) { FailVerifyCount = 0 };
        var okSession = NewSession(okDialect);

        await using (await okSession.OpenConnectionAsync(ct)) { }
        await using (await okSession.OpenConnectionAsync(ct)) { }
        Assert.Equal(1, okDialect.VerifyCalls);

        log.Clear();
        var failingDialect = new FakeDialect(log) { FailVerifyCount = 2 };
        var failingSession = NewSession(failingDialect);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failingSession.OpenConnectionAsync(ct));
        Assert.Equal(1, failingDialect.VerifyCalls);
        Assert.Contains("conn-dispose", log);

        // A failure is never cached; once the invariant holds, verification caches on that success.
        log.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingSession.OpenConnectionAsync(ct));
        Assert.Equal(2, failingDialect.VerifyCalls);
        Assert.Contains("conn-dispose", log);

        await using (await failingSession.OpenConnectionAsync(ct)) { }
        await using (await failingSession.OpenConnectionAsync(ct)) { }
        Assert.Equal(3, failingDialect.VerifyCalls);

        // OutboxSourceDialect does not forward VerifyOwnedConnectionAsync: outbox source writes open
        // READ COMMITTED blocks themselves, so a CockroachDB producer database may remain SERIALIZABLE.
        var outboxInner = new FakeDialect(log) { FailVerifyCount = int.MaxValue };
        var outboxSession = NewSession(new OutboxSourceDialect(outboxInner));
        await using (await outboxSession.OpenConnectionAsync(ct)) { }
        Assert.Equal(0, outboxInner.VerifyCalls);
    }

    // The provider catalog selects the command form. This fake records execution boundaries and
    // injects failures at points that are difficult to trigger deterministically with real drivers.
    [Fact]
    public async Task A_broken_step_connection_does_not_replace_the_open_failure_during_disposal()
    {
        var log = new List<string>();
        var session = NewSession(new FakeDialect(log) { BreakOpenAndDisposal = true });
        await Assert.ThrowsAsync<LostConnectionException>(() => session.BeginStepTransactionAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["open", "conn-dispose"], log);
    }

    [Fact]
    public async Task A_step_cannot_open_an_owned_connection_under_an_ambient_transaction()
    {
        var log = new List<string>();
        using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var session = NewSession(new FakeDialect(log));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginStepTransactionAsync(TestContext.Current.CancellationToken));
        Assert.Empty(log);
    }

    private sealed class FakeDialect(List<string> log) : ISqlDialect
    {
        public bool BreakOpenAndDisposal { get; init; }
        public Func<int, bool> FailExecuteWhile { get; init; } = static _ => false;

        public Func<int, bool> FailTransactionDisposeWhile { get; init; } = static _ => false;

        public Func<int, bool> FailCommitWhile { get; init; } = static _ => false;

        public bool LoseConnectionAtCommit { get; init; }

        public bool OpensInlineTransaction { get; init; }

        public bool OpensInlineTransactionOnlyWhenMultiStatement { get; init; }

        public bool SplitsInlineStatements { get; init; }

        public bool ResultSetIsLastFlag { get; init; }

        public Func<int, (int Fields, int Value)>? SplitResultForExecution { get; init; }

        public bool ResultSetIsLast => ResultSetIsLastFlag;

        // Result sets with no column ahead of the answer, as a batch's lock statements return them.
        public int LockStatements { get; init; }

        public bool EmptyAnswer { get; init; }

        public bool FailReaderDispose { get; init; }

        public bool FailCommandDispose { get; init; }

        public Func<int, bool> FailTrailingWhile { get; init; } = static _ => false;

        public int RoutineCalls { get; private set; }

        public int FailVerifyCount { get; init; }

        public int VerifyCalls { get; private set; }

        public DbCommand? LastCommand { get; set; }

        public int Executions { get; private set; }

        public int Transactions { get; private set; }

        public int Commits { get; private set; }

        public DbProvider Provider => DbProvider.Sqlite;

        public string DialectToken => "sqlite";

        public bool OwnsWriteTransaction { get; init; } = true;

        public bool IsTransientConflict(Exception exception) => exception is TransientException;

        public DbConnection CreateConnection(string connectionString) => new FakeConnection(this, log);

        public ValueTask VerifyOwnedConnectionAsync(DbConnection connection, CancellationToken ct)
        {
            VerifyCalls++;
            if (VerifyCalls <= FailVerifyCount)
            {
                throw new InvalidOperationException("Server isolation rejected.");
            }

            return ValueTask.CompletedTask;
        }

        public bool OwnsConnection(DbConnection connection) => connection is FakeConnection;

        public DbTransaction? BeginOwnedWriteTransaction(DbConnection connection) => Begin(OwnsWriteTransaction, "begin", connection);

        public DbTransaction? BeginInlineWriteTransaction(DbConnection connection, bool multiStatement) =>
            Begin(OpensInlineTransaction || (OpensInlineTransactionOnlyWhenMultiStatement && multiStatement), "begin-block", connection);

        public bool SplitInlineStatements(DbConnection connection) => SplitsInlineStatements;

        private FakeTransaction? Begin(bool opens, string entry, DbConnection connection)
        {
            if (!opens)
            {
                return null;
            }
            log.Add(entry);
            Transactions++;
            return new FakeTransaction(this, (FakeConnection)connection, log, Transactions);
        }

        public bool ShouldFailDispose(int transactionOrdinal) => FailTransactionDisposeWhile(transactionOrdinal);

        public void ConfigureRoutineCommand(DbCommand command, string schema, string routineName)
        {
            RoutineCalls++;
            command.CommandText = routineName;
        }

        public bool ShouldFailExecute()
        {
            Executions++;
            return FailExecuteWhile(Executions);
        }

        public Exception? CommitFailure()
        {
            Commits++;
            return FailCommitWhile(Commits) ? new TransientException()
                : LoseConnectionAtCommit ? new LostConnectionException()
                : null;
        }

        public DbParameter CreateParameter(DbParameterSpec spec) => throw new NotSupportedException();

        public void BindExcludedDefinitionIds(DbCommand command, int[]? definitionIds) => throw new NotSupportedException();

        public void BindHeldLeases(
            DbCommand command,
            IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
            IReadOnlyList<LockToken> locks
        ) => throw new NotSupportedException();

        public void BindEnqueueJob(DbCommand command, JobEnqueueValues row, Guid jobRef, string schema) =>
            throw new NotSupportedException();

        public void BindEnqueueJobs(DbCommand command, IReadOnlyList<JobEnqueueValues> rows, IReadOnlyList<Guid> jobRefs, string schema) =>
            throw new NotSupportedException();

        public void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema) =>
            throw new NotSupportedException();

        public void BindRegisterSchedules(
            DbCommand command,
            IReadOnlyList<DefinitionSchedules> definitions,
            IReadOnlyList<Guid> slotRefs,
            string schema
        ) => throw new NotSupportedException();

        public void BindCompleteExecutions(DbCommand command, CompleteExecutionsCommand request, string schema) =>
            throw new NotSupportedException();

        public void BindAdmitScheduleFirings(DbCommand command, AdmitScheduleFiringsCommand request) => throw new NotSupportedException();

        public void BindPublishCalendar(DbCommand command, IReadOnlyList<PublishCalendarValues> rows) => throw new NotSupportedException();
    }

    private sealed class FakeConnection(FakeDialect dialect, List<string> log) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "acta";

        public override string DataSource => "fake";

        public override string ServerVersion => "0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open()
        {
            log.Add("open");
            if (dialect.BreakOpenAndDisposal)
            {
                throw new LostConnectionException();
            }
            _state = ConnectionState.Open;
        }

        protected override DbCommand CreateDbCommand() => new FakeCommand(dialect, log) { DbConnectionAccessor = this };

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                log.Add("conn-dispose");
                if (dialect.BreakOpenAndDisposal)
                {
                    throw new TransientException();
                }
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FakeTransaction(FakeDialect dialect, FakeConnection connection, List<string> log, int ordinal) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;

        protected override System.Data.Common.DbConnection? DbConnection => connection;

        public override void Commit()
        {
            if (dialect.CommitFailure() is { } failure)
            {
                log.Add("commit-failed");
                throw failure;
            }

            log.Add("commit");
        }

        public override void Rollback() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing && dialect.ShouldFailDispose(ordinal))
            {
                log.Add("tx-dispose-failed");
                throw new InvalidOperationException("The rollback could not be performed on an aborted connection.");
            }

            if (disposing)
            {
                log.Add("tx-dispose");
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FakeCommand(FakeDialect dialect, List<string> log) : DbCommand
    {
        public override ValueTask DisposeAsync() =>
            dialect.FailCommandDispose ? ValueTask.FromException(new TransientException()) : base.DisposeAsync();

        public DbConnection? DbConnectionAccessor { get; init; }

        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; } = CommandType.Text;

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override System.Data.Common.DbConnection? DbConnection
        {
            get => DbConnectionAccessor;
            set { }
        }

        protected override System.Data.Common.DbParameterCollection DbParameterCollection { get; } = new FakeParameterCollection();

        protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery()
        {
            dialect.LastCommand = this;
            if (dialect.ShouldFailExecute())
            {
                throw new TransientException();
            }

            log.Add("execute");
            return 1;
        }

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            ExecuteNonQuery();
            return new FakeReader(dialect, log);
        }
    }

    private sealed class FakeReader(FakeDialect dialect, List<string> log) : DbDataReader
    {
        public override ValueTask DisposeAsync() =>
            dialect.FailReaderDispose ? ValueTask.FromException(new TransientException()) : base.DisposeAsync();

        // The lock statements' result sets, then the answer, then a trailing statement of another shape.
        private int _result;
        private bool _read;

        private readonly (int Fields, int Value)? _splitResult = dialect.SplitResultForExecution?.Invoke(dialect.Executions);

        private bool OnLock => _splitResult is { Fields: 0 } || (_splitResult is null && _result < dialect.LockStatements);

        public override bool Read()
        {
            if (_splitResult is { } split)
            {
                if (_read || split.Fields == 0)
                {
                    return false;
                }

                _read = true;
                return true;
            }

            if (_read || (_result == dialect.LockStatements && dialect.EmptyAnswer))
            {
                return false;
            }
            _read = true;
            return true;
        }

        public override bool NextResult()
        {
            if (_splitResult is not null)
            {
                log.Add("reader-drained");
                return false;
            }

            if (dialect.FailTrailingWhile(dialect.Executions))
            {
                throw new TransientException();
            }
            _read = false;
            if (++_result <= dialect.LockStatements + 1)
            {
                return true;
            }
            log.Add("reader-drained");
            return false;
        }

        public override object GetValue(int ordinal) =>
            _splitResult is { } split
                ? (split.Fields == 0 ? throw new InvalidOperationException("Statement selects no column.") : split.Value)
            : OnLock ? throw new InvalidOperationException("A lock statement selects no column.")
            : _result == dialect.LockStatements ? 7
            : "different trailing shape";

        public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

        public override int FieldCount => OnLock ? 0 : 1;
        public override bool HasRows => true;
        public override bool IsClosed => false;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(0);

        public override string GetName(int ordinal) => "result";

        public override int GetOrdinal(string name) => 0;

        public override bool IsDBNull(int ordinal) => false;

        public override Type GetFieldType(int ordinal) => GetValue(ordinal).GetType();

        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

        public override int GetValues(object[] values)
        {
            values[0] = GetValue(0);
            return 1;
        }

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException();

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetString(int ordinal) => (string)GetValue(ordinal);
    }

    // Never populated: the test's bind action adds nothing, so every member is unreachable ceremony the
    // DbCommand contract still requires.
    private sealed class FakeParameterCollection : DbParameterCollection
    {
        public override int Count => 0;

        public override object SyncRoot { get; } = new();

        public override int Add(object value) => throw new NotSupportedException();

        public override void AddRange(Array values) => throw new NotSupportedException();

        public override void Clear() { }

        public override bool Contains(object value) => false;

        public override bool Contains(string value) => false;

        public override void CopyTo(Array array, int index) { }

        public override IEnumerator GetEnumerator() => Array.Empty<DbParameter>().GetEnumerator();

        public override int IndexOf(object value) => -1;

        public override int IndexOf(string parameterName) => -1;

        public override void Insert(int index, object value) => throw new NotSupportedException();

        public override void Remove(object value) => throw new NotSupportedException();

        public override void RemoveAt(int index) => throw new NotSupportedException();

        public override void RemoveAt(string parameterName) => throw new NotSupportedException();

        protected override DbParameter GetParameter(int index) => throw new NotSupportedException();

        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();

        protected override void SetParameter(int index, DbParameter value) => throw new NotSupportedException();

        protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
    }
}
