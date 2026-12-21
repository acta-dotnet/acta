using Acta.Emit.Features.Migrations;
using Acta.Emit.Shared.Model;
using Acta.Emit.Shared.Sql;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

/// <summary>
/// The rules of the released contract, each over a small contract written here: what a later tree may not take away
/// from a release or change in it, and what it may add (CONTRIBUTING.md, "Schema migrations").
/// </summary>
public sealed class ReleasedContractTests
{
    private const string Init = "M20260101000000_init";

    private static readonly string[] Both = ["pg", "mssql"];

    private static readonly ReleasedTable Orders = new(
        "orders",
        "pk_orders(order_id)|manual=False",
        [new("order_id", "Int64|0|0|0|False|None|", NeedsValue: true), new("note", "String|200|0|0|True|None|", NeedsValue: false)],
        [new("ux_orders_ref", "U|cols=order_ref|inc=|desc=|filter=", Both), new("ix_orders_state", "I|cols=state|inc=|desc=|filter=", Both)]
    );

    private static readonly ReleasedContract Released = new(
        Map(("pg", Map((Init, "aaa"))), ("mssql", Map((Init, "bbb")))),
        [Orders],
        Map(
            ("pg", Map(("claim_orders", "(p_limit INT4) RETURNS TABLE (order_id BIGINT)"))),
            ("mssql", Map(("claim_orders", "@p_limit INT")))
        ),
        Map(("enqueue_orders", "order_id BIGINT NOT NULL"))
    );

    private static readonly (string Change, ReleasedContract Later, string Sentence)[] Refused =
    [
        ("a table removed", Released with { Tables = [] }, "orders: the released table is gone."),
        ("a column removed", WithOrders(Orders with { Columns = [Orders.Columns[0]] }), "orders.note: the released column is gone."),
        (
            "a column made wider",
            WithOrders(Orders with { Columns = [Orders.Columns[0], new("note", "String|400|0|0|True|None|", false)] }),
            "orders.note: the released column's type, size, nullability or default changed."
        ),
        (
            "a primary key changed",
            WithOrders(Orders with { PrimaryKey = "pk_orders(order_id,tenant_id)|manual=False" }),
            "orders: the primary key changed."
        ),
        (
            "a unique index removed",
            WithOrders(Orders with { Indexes = [Orders.Indexes[1]] }),
            "orders.ux_orders_ref: the released index is gone on pg, mssql, and earlier statements name it."
        ),
        (
            "a unique index given another key column",
            WithOrders(
                Orders with
                {
                    Indexes = [new("ux_orders_ref", "U|cols=order_ref,tenant_id|inc=|desc=|filter=", Both), Orders.Indexes[1]],
                }
            ),
            IndexChanged("ux_orders_ref")
        ),
        (
            "a unique index made not unique",
            WithOrders(Orders with { Indexes = [new("ux_orders_ref", "I|cols=order_ref|inc=|desc=|filter=", Both), Orders.Indexes[1]] }),
            IndexChanged("ux_orders_ref")
        ),
        (
            "an index under another filter",
            WithOrders(
                Orders with
                {
                    Indexes = [Orders.Indexes[0], new("ix_orders_state", "I|cols=state|inc=|desc=|filter=state > 0", Both)],
                }
            ),
            IndexChanged("ix_orders_state")
        ),
        (
            "an index whose released key column no longer leads it",
            WithOrders(Orders with { Indexes = [Orders.Indexes[0], new("ix_orders_state", "I|cols=note,state|inc=|desc=|filter=", Both)] }),
            IndexChanged("ix_orders_state")
        ),
        (
            "any other index removed",
            WithOrders(Orders with { Indexes = [Orders.Indexes[0]] }),
            "orders.ix_orders_state: the released index is gone on pg, mssql, and earlier statements name it."
        ),
        (
            "an index kept on one provider only",
            WithOrders(Orders with { Indexes = [Orders.Indexes[0], new("ix_orders_state", "I|cols=state|dialects=pg", ["pg"])] }),
            "orders.ix_orders_state: the released index is gone on mssql, and earlier statements name it."
        ),
        ("a PostgreSQL routine removed", WithRoutines("pg"), "pg claim_orders: the released routine is gone."),
        ("a SQL Server routine removed", WithRoutines("mssql"), "mssql claim_orders: the released routine is gone."),
        (
            "a PostgreSQL routine's result changed",
            WithRoutines("pg", ("claim_orders", "(p_limit INT4) RETURNS TABLE (order_id BIGINT, state SMALLINT)")),
            "pg claim_orders: the released routine's parameters or result changed. Another shape ships under a new name beside it."
        ),
        (
            "a SQL Server routine's parameters changed",
            WithRoutines("mssql", ("claim_orders", "@p_limit INT, @p_tenant INT")),
            "mssql claim_orders: the released routine's parameters or result changed. Another shape ships under a new name beside it."
        ),
        ("a table type removed", Released with { TableTypes = Map<string>() }, "mssql enqueue_orders: the released table type is gone."),
        (
            "a table type changed",
            Released with
            {
                TableTypes = Map(("enqueue_orders", "order_id BIGINT NOT NULL, note NVARCHAR(200) NULL")),
            },
            "mssql enqueue_orders: the released table type changed."
        ),
        (
            "a migration edited",
            Released with
            {
                Migrations = Map(("pg", Map((Init, "edited"))), ("mssql", Map((Init, "bbb")))),
            },
            $"pg: the released migration {Init} was edited. A change ships as a new migration."
        ),
        (
            "a migration removed",
            Released with
            {
                Migrations = Map(("pg", Map((Init, "aaa")))),
            },
            $"mssql: the released migration {Init} is gone."
        ),
        (
            "a new column that every insert must fill",
            WithOrders(Orders with { Columns = [.. Orders.Columns, new("tenant_id", "Int32|0|0|0|False|None|", NeedsValue: true)] }),
            "orders.tenant_id: a new column on a released table is NOT NULL with no default, so an earlier release's insert fails."
        ),
    ];

    private static readonly (string Change, ReleasedContract Later)[] Allowed =
    [
        ("nothing", Released),
        (
            "a new table, with a column every insert must fill",
            Released with
            {
                Tables = [Orders, new("tenants", "pk_tenants(tenant_id)", [new("tenant_id", "Int32|0|0|0|False|None|", true)], [])],
            }
        ),
        (
            "a new column that an insert may leave out",
            WithOrders(Orders with { Columns = [.. Orders.Columns, new("tenant_id", "Int32|0|0|0|True|None|", NeedsValue: false)] })
        ),
        ("a new index", WithOrders(Orders with { Indexes = [.. Orders.Indexes, new("ix_orders_note", "I|cols=note", ["pg"])] })),
        (
            "an index that is not unique, repaired: a key column after its own, an included one, another order, one more provider",
            WithOrders(
                Orders with
                {
                    Indexes =
                    [
                        Orders.Indexes[0],
                        new(
                            "ix_orders_state",
                            "I|cols=state,note|inc=order_ref|desc=state|filter=|dialects=pg,mssql,sqlite",
                            [.. Both, "sqlite"]
                        ),
                    ],
                }
            )
        ),
        (
            "a unique index with an included column",
            WithOrders(Orders with { Indexes = [new("ux_orders_ref", "U|cols=order_ref|inc=note|desc=|filter=", Both), Orders.Indexes[1]] })
        ),
        (
            "a new routine beside the released one",
            WithRoutines("pg", ("claim_orders", "(p_limit INT4) RETURNS TABLE (order_id BIGINT)"), ("claim_orders_again", "()"))
        ),
        (
            "a new table type",
            Released with
            {
                TableTypes = Map(("enqueue_orders", "order_id BIGINT NOT NULL"), ("enqueue_notes", "note NVARCHAR(200) NULL")),
            }
        ),
        (
            "a new migration, and a new provider",
            Released with
            {
                Migrations = Map(
                    ("pg", Map((Init, "aaa"), ("M20260201000000_add_tenant", "ccc"))),
                    ("mssql", Map((Init, "bbb"))),
                    ("sqlite", Map(("M20260201000000_init", "ddd")))
                ),
            }
        ),
    ];

    private static string IndexChanged(string index) =>
        $"orders.{index}: the released index changed in what earlier statements rest on: whether it is unique, its filter, or its key columns.";

    public static TheoryData<string> RefusedChanges => [.. Refused.Select(r => r.Change)];

    public static TheoryData<string> AllowedChanges => [.. Allowed.Select(a => a.Change)];

    [Theory]
    [MemberData(nameof(RefusedChanges))]
    public void What_breaks_a_released_worker_is_named(string change)
    {
        var (_, later, sentence) = Refused.Single(r => r.Change == change);

        Assert.Equal([sentence], ReleasedContract.Violations(Released, later));
    }

    [Theory]
    [MemberData(nameof(AllowedChanges))]
    public void What_breaks_no_released_worker_is_allowed(string change) =>
        Assert.Empty(ReleasedContract.Violations(Released, Allowed.Single(a => a.Change == change).Later));

    [Fact]
    public void A_routines_header_is_its_parameters_and_result_and_never_its_body()
    {
        const string postgres = """
            CREATE OR REPLACE FUNCTION {{schema}}.claim_orders(
                p_limit INT4
            )
            RETURNS TABLE (order_id BIGINT)
            LANGUAGE plpgsql
            AS $$
            BEGIN
                RETURN QUERY SELECT 1::BIGINT;
            END;
            $$;
            """;
        const string sqlServer = """
            CREATE OR ALTER PROCEDURE {{schema}}.claim_orders
                @p_limit INT
            AS
            BEGIN
                SELECT 1;
            END;
            """;

        Assert.Equal([("claim_orders", "(p_limit INT4)RETURNS TABLE(order_id BIGINT)")], ReleasedContract.RoutineHeaders(postgres));
        Assert.Equal([("claim_orders", "@p_limit INT")], ReleasedContract.RoutineHeaders(sqlServer));
        Assert.Equal(
            ReleasedContract.RoutineHeaders(postgres),
            ReleasedContract.RoutineHeaders(postgres.Replace("SELECT 1::BIGINT", "SELECT 2::BIGINT", StringComparison.Ordinal))
        );
        // Nor its layout, nor a line comment.
        Assert.Equal(
            ReleasedContract.RoutineHeaders(postgres),
            ReleasedContract.RoutineHeaders(
                postgres
                    .Replace("p_limit INT4", "p_limit INT4 -- how many", StringComparison.Ordinal)
                    .Replace("TABLE (order_id BIGINT)", "TABLE (\n    order_id BIGINT\n)", StringComparison.Ordinal)
            )
        );
    }

    [Theory]
    [InlineData("CREATE OR REPLACE FUNCTION {{schema}}.claim_orders() RETURNS INT4 LANGUAGE sql AS $$ SELECT 1 $$;")]
    [InlineData("create or replace function {{schema}}.claim_orders()\nlanguage sql as $$ select 1 $$;")]
    [InlineData("CREATE PROC {{schema}}.claim_orders\nAS\nSELECT 1;")]
    public void A_routine_whose_header_cannot_be_read_stops_the_capture(string sql) =>
        Assert.Throws<InvalidOperationException>(() => ReleasedContract.RoutineHeaders(sql));

    /// <summary>The unit-test form of the check's first half: the tree keeps everything the committed file holds.</summary>
    [Fact]
    public void The_tree_keeps_what_the_committed_file_says_was_released()
    {
        var root = IntegrationConfig.FindRepoRoot();
        var live = ReleasedContract.Capture(SchemaModel.Discover(), MigrationObjects.All(root), root);
        var committed = ReleaseGuard.Committed(root);

        Assert.NotNull(committed);
        Assert.Empty(ReleasedContract.Violations(committed, live));

        // Every part is read from the sources by a pattern, so an empty part means its pattern stopped matching.
        Assert.NotEmpty(live.Tables);
        Assert.NotEmpty(live.TableTypes);
        Assert.All(["pg", "mssql"], dialect => Assert.NotEmpty(live.Routines[dialect]));
        Assert.All(["pg", "mssql", "sqlite"], provider => Assert.NotEmpty(live.Migrations[provider]));

        // A storage setting may be tuned, so none is recorded, and an index is recorded with the providers that have it.
        Assert.DoesNotMatch("identityCache|mssqlFillFactor", live.ToJson());
        var locks = live.Tables.Single(t => t.Table == "locks");
        Assert.Equal(["mssql", "pg", "sqlite"], locks.Indexes.Single(i => i.Name == "ix_locks_reclaim_expired").Providers.Order());
        Assert.Equal(
            [("expires_at_utc", true), ("next_start_at_utc", false)],
            locks.Columns.Where(c => c.Name is "expires_at_utc" or "next_start_at_utc").Select(c => (c.Name, c.NeedsValue))
        );
    }

    [Fact]
    public void A_contract_reads_back_from_its_file_as_it_was_written() =>
        Assert.Equal(Released.ToJson(), ReleasedContract.Load(Released.ToJson()).ToJson());

    private static IReadOnlyDictionary<string, T> Map<T>(params (string Key, T Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static ReleasedContract WithOrders(ReleasedTable orders) => Released with { Tables = [orders] };

    /// <summary>The released contract with one dialect's routines replaced.</summary>
    private static ReleasedContract WithRoutines(string dialect, params (string Name, string Header)[] routines) =>
        Released with
        {
            Routines = Released.Routines.ToDictionary(r => r.Key, r => r.Key == dialect ? Map(routines) : r.Value, StringComparer.Ordinal),
        };
}
