using System.Data;
using System.Data.Common;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Api;

/// <summary>
/// Verifies that <see cref="ListEventsHandler"/> narrows worker-filtered queries to implied indexed predicates:
/// worker lifecycle events bind <c>(EntityKind.Worker, worker_id)</c> for <c>ix_events_entity_timeline</c>, and
/// any worker-filtered query without an explicit namespace scopes to the worker's own namespace for <c>pk_events</c>.
/// </summary>
public sealed class ListEventsWorkerFilterTests
{
    private static readonly WorkerRef ResolvedWorkerRef = WorkerRef.New();
    private const int ResolvedWorkerId = 42;
    private const string ResolvedNamespace = "billing";

    [Theory]
    [InlineData(EventCode.WorkerStarted)]
    [InlineData(EventCode.WorkerStopped)]
    [InlineData(EventCode.WorkerDied)]
    public async Task Worker_lifecycle_event_filter_binds_worker_subject_and_namespace(EventCode code)
    {
        var session = new CapturingSession();
        var handler = CreateHandler(session);

        await handler.HandleAsync(new ListEventsQuery(Worker: ResolvedWorkerRef, EventCode: code), TestContext.Current.CancellationToken);

        Assert.Equal(ResolvedNamespace, session.Param("@p_namespace_name"));
        Assert.Equal((byte)EntityKind.Worker, Convert.ToByte(session.Param("@p_entity_code")));
        Assert.Equal((long)ResolvedWorkerId, Convert.ToInt64(session.Param("@p_entity_id")));
        Assert.Equal(ResolvedWorkerId, Convert.ToInt32(session.Param("@p_worker_id")));
        Assert.Equal((byte)code, Convert.ToByte(session.Param("@p_event_code")));
    }

    [Fact]
    public async Task Worker_entity_without_entity_id_binds_resolved_worker_id()
    {
        var session = new CapturingSession();
        var handler = CreateHandler(session);

        await handler.HandleAsync(
            new ListEventsQuery(Worker: ResolvedWorkerRef, Entity: EntityKind.Worker),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ResolvedNamespace, session.Param("@p_namespace_name"));
        Assert.Equal((byte)EntityKind.Worker, Convert.ToByte(session.Param("@p_entity_code")));
        Assert.Equal((long)ResolvedWorkerId, Convert.ToInt64(session.Param("@p_entity_id")));
    }

    [Fact]
    public async Task General_worker_filter_scopes_to_worker_namespace_without_overwriting_entity()
    {
        var session = new CapturingSession();
        var handler = CreateHandler(session);

        await handler.HandleAsync(
            new ListEventsQuery(Worker: ResolvedWorkerRef, Entity: EntityKind.Job),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ResolvedNamespace, session.Param("@p_namespace_name"));
        Assert.Equal((byte)EntityKind.Job, Convert.ToByte(session.Param("@p_entity_code")));
        Assert.Null(session.Param("@p_entity_id"));
    }

    [Fact]
    public async Task Explicit_namespace_and_entity_id_are_never_overwritten()
    {
        var session = new CapturingSession();
        var handler = CreateHandler(session);

        await handler.HandleAsync(
            new ListEventsQuery(
                JobNamespace: "orders",
                Worker: ResolvedWorkerRef,
                Entity: EntityKind.Worker,
                EntityId: 99,
                EventCode: EventCode.WorkerStarted
            ),
            TestContext.Current.CancellationToken
        );

        Assert.Equal("orders", session.Param("@p_namespace_name"));
        Assert.Equal((byte)EntityKind.Worker, Convert.ToByte(session.Param("@p_entity_code")));
        Assert.Equal(99L, Convert.ToInt64(session.Param("@p_entity_id")));
    }

    private static ListEventsHandler CreateHandler(CapturingSession session)
    {
        var ledger = new GetLedgerHandler(
            session,
            new LedgerRegistry(new SqlProviderOptions { ConnectionString = "Data Source=:memory:" })
        );
        var getJobId = new GetJobIdHandler(ledger, null!, null!, null!);
        var getWorker = new GetWorkerHandler(ledger, session);
        return new ListEventsHandler(getJobId, getWorker, session);
    }

    private sealed class CapturingSession : DbSessionStub
    {
        private readonly Dictionary<string, object?> _listParams = new(StringComparer.Ordinal);

        public object? Param(string name) => _listParams.GetValueOrDefault(name);

        public override Task<T> QueryAsync<T>(
            string stem,
            Action<DbCommand> bind,
            Func<DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken ct
        )
        {
            if (stem == "GetWorker")
            {
                var table = new DataTable();
                table.Columns.Add("worker_ref", typeof(Guid));
                table.Columns.Add("worker_id", typeof(int));
                table.Columns.Add("job_namespace", typeof(string));
                table.Columns.Add("status", typeof(byte));
                table.Columns.Add("host_name", typeof(string));
                table.Columns.Add("deployment_version", typeof(string));
                table.Columns.Add("engine_version", typeof(string));
                table.Columns.Add("dotnet_version", typeof(string));
                table.Columns.Add("process_id", typeof(int));
                table.Columns.Add("max_concurrent_executors", typeof(int));
                table.Columns.Add("last_seen_at_utc", typeof(DateTime));
                table.Columns.Add("stale", typeof(bool));
                table.Columns.Add("started_at_utc", typeof(DateTime));
                table.Columns.Add("modified_at_utc", typeof(DateTime));
                var now = DateTime.UtcNow;
                table.Rows.Add(
                    ResolvedWorkerRef.Value,
                    ResolvedWorkerId,
                    ResolvedNamespace,
                    (byte)WorkerStatus.Active,
                    "host-1",
                    "1.0.0",
                    "1.0.0",
                    "10.0",
                    1234,
                    4,
                    now,
                    false,
                    now,
                    now
                );
                return read(table.CreateDataReader(), ct);
            }

            if (stem == "ListEvents")
            {
                using var cmd = new SqliteCommand();
                bind(cmd);
                foreach (DbParameter p in cmd.Parameters)
                {
                    _listParams[p.ParameterName] = p.Value is DBNull ? null : p.Value;
                }
            }

            return read(new DataTable().CreateDataReader(), ct);
        }
    }
}
