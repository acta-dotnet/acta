using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

public sealed class ServerTuningTests
{
    private static readonly RunPlan Plan = Protocol.Plan("quick", ["pg", "mssql"], 1729);

    [Theory]
    [InlineData(40L * 1024, 27308)]
    [InlineData(96L * 1024, 32768)]
    [InlineData(12L * 1024, 8192)]
    public void The_memory_cap_is_two_thirds_of_the_docker_vm_up_to_32_gb(long vmMb, int capMb)
    {
        Assert.Equal(capMb, ServerTuning.MemoryCapMb(Plan, vmMb * 1048576));
    }

    [Fact]
    public void Two_containers_side_by_side_split_the_cap_one_would_take_alone()
    {
        Assert.Equal(16000, ServerTuning.MemoryCapMb(Plan, 48000L * 1048576, 0.5));
    }

    [Fact]
    public void A_docker_vm_too_small_for_an_8_gb_cap_refuses_to_start()
    {
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => ServerTuning.MemoryCapMb(Plan, 12000L * 1048576));
        Assert.Contains("8192 MB", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(6, 6)]
    [InlineData(32, 8)]
    public void Tempdb_gets_one_data_file_per_visible_cpu_between_four_and_eight(int cpus, int files)
    {
        Assert.Equal(files, ServerTuning.TempdbDataFiles(Plan, cpus));
    }

    [Fact]
    public void Postgres_allows_the_largest_fleet_on_the_driver_pool_plus_the_controller()
    {
        Assert.Equal(4 * 100 + 512 + 16 + 64, ServerTuning.MaxConnections(Plan));
        Assert.Equal(24 * 100 + 512 + 16 + 64, ServerTuning.MaxConnections(Protocol.Plan("release", ["pg"], 1729)));
    }

    [Fact]
    public void Postgres_sizes_its_memory_from_the_cap()
    {
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["shared_buffers"] = "8008MB",
                ["effective_cache_size"] = "24024MB",
                ["maintenance_work_mem"] = "1024MB",
                ["max_wal_size"] = "8192MB",
                ["max_connections"] = "992",
            },
            ServerTuning.PostgresFlags(Plan, 32032)
        );
        Assert.Equal(8008, ServerTuning.ShmSizeMb(Plan, 32032));
        Assert.Equal(8192, ServerTuning.ShmSizeMb(Plan, 32768));
    }

    [Fact]
    public void Sql_server_leaves_fifteen_percent_of_the_cap_to_the_os_and_sizes_tempdb_uniformly()
    {
        var settings = ServerTuning.SqlServerSettings(Plan, 32032, 32);
        Assert.Equal("27227", settings["max_server_memory_mb"]);
        Assert.Equal("8", settings["max_degree_of_parallelism"]);
        Assert.Equal("50", settings["cost_threshold_for_parallelism"]);
        Assert.Equal("1", settings["optimize_for_ad_hoc_workloads"]);
        Assert.Equal("1", settings["memory_optimized_tempdb_metadata"]);
        Assert.Equal("on", settings["trace_flag_3979"]);
        Assert.Equal("8 x 1024 MB, growth 256 MB", settings["tempdb_data_files"]);
        Assert.Equal("1 x 1024 MB, growth 256 MB", settings["tempdb_log_files"]);
        Assert.Equal("1 x 4096 MB, growth 512 MB", ServerTuning.SqlServerDatabaseFiles(Plan)["database_data_files"]);
        Assert.Equal("1 x 2048 MB, growth 512 MB", ServerTuning.SqlServerDatabaseFiles(Plan)["database_log_files"]);
    }

    [Fact]
    public void Files_of_unequal_size_or_percent_growth_read_differently_from_uniform_files()
    {
        Assert.Equal(
            "1 x 8 MB, growth 10%; 3 x 1024 MB, growth 256 MB",
            ServerTuning.Files([(1024, 256, false), (8, 10, true), (1024, 256, false), (1024, 256, false)])
        );
    }

    [Fact]
    public void A_readback_that_differs_or_is_missing_is_named_and_extra_readback_is_ignored()
    {
        var requested = new Dictionary<string, string>
        {
            ["shared_buffers"] = "8008MB",
            ["max_connections"] = "500",
            ["autovacuum"] = "on",
        };
        var readback = new Dictionary<string, string>
        {
            ["shared_buffers"] = "128MB",
            ["max_connections"] = "500",
            ["container_image_digest"] = "sha256:0",
        };
        string[] expected = ["shared_buffers: requested 8008MB, read 128MB", "autovacuum: requested on, read nothing"];
        Assert.Equal(expected, ServerTuning.Mismatches(requested, readback));
        Assert.Empty(ServerTuning.Mismatches(requested, new Dictionary<string, string>(requested)));
    }

    [Fact]
    public void A_compose_server_run_is_a_valid_plan()
    {
        Protocol.Validate(Plan with { UseComposeServers = true });
    }

    [Fact]
    public void On_an_external_server_postgres_skips_the_database_crash_and_the_plan_stays_valid()
    {
        var owned = Protocol.Plan("check", ["pg", "mssql"], 1729);
        var external = Protocol.OnExternalServer(owned);

        Protocol.Validate(external);
        Assert.Null(ScenarioRunner.Unwritten(owned.Scenario("database-crash"), "pg"));
        Assert.NotNull(ScenarioRunner.Unwritten(external.Scenario("database-crash"), "pg"));
        Assert.Null(ScenarioRunner.Unwritten(external.Scenario("database-crash"), "mssql"));
        Assert.Null(ScenarioRunner.Unwritten(external.Scenario("database-disconnect"), "pg"));
        CaseResult[] skipped = [CaseResult.NotApplicable("database-crash", "pg", "skipped")];
        Assert.Empty(CoveragePolicy.Missing(external with { Scenarios = [external.Scenario("database-crash")] }, "pg", skipped));
        Assert.Single(CoveragePolicy.Missing(owned with { Scenarios = [owned.Scenario("database-crash")] }, "pg", skipped));
    }

    [Fact]
    public void Cockroach_and_yugabyte_size_memory_and_connections_from_the_protocol()
    {
        var quick = Protocol.Plan("quick", ["cockroach", "yugabyte"], 1729);
        Assert.Equal((8008, 8008), ServerTuning.CockroachMemoryMb(quick, 32032));
        Assert.Equal((256, 256), ServerTuning.CockroachMemoryMb(quick, 512));
        Assert.Equal((1024, 544), ServerTuning.YugabyteSettings(quick, "yugabyte"));
        var singleWorker = Protocol.Plan("quick", ["yugabyte"], 1729, ["drain-one-worker"]);
        Assert.Equal((1024, 500), ServerTuning.YugabyteSettings(singleWorker, "yugabyte"));
        var check = Protocol.Plan("check", ["yugabyte"], 1729);
        Assert.Equal((1024, 1744), ServerTuning.YugabyteSettings(check, "yugabyte"));
        var release = Protocol.Plan("release", ["yugabyte"], 1729);
        Assert.Equal((1024, 1744), ServerTuning.YugabyteSettings(release, "yugabyte"));
        Assert.Equal("pg", Protocol.Dialect("cockroach"));
        Assert.Equal("pg", Protocol.Dialect("yugabyte"));
        Assert.Equal("pg", Protocol.Dialect("cockroach-cluster"));
        Assert.Equal("pg", Protocol.Dialect("yugabyte-cluster"));
        Assert.True(Protocol.IsCluster("cockroach-cluster"));
        Assert.True(Protocol.IsCluster("yugabyte-cluster"));
        Assert.False(Protocol.IsCluster("cockroach"));
        Assert.Equal("single_node_durable", Protocol.DurabilityTrack(["pg", "cockroach"]));
        Assert.Equal("multi_node_durable", Protocol.DurabilityTrack(["cockroach-cluster", "yugabyte-cluster"]));
        Assert.Equal("mixed_durable", Protocol.DurabilityTrack(["pg", "cockroach-cluster"]));
        var clusterQuick = Protocol.Plan("quick", ["yugabyte-cluster"], 1729);
        Assert.Equal((1024, 544), ServerTuning.YugabyteSettings(clusterQuick, "yugabyte-cluster"));
        var clusterCheck = Protocol.Plan("check", ["yugabyte-cluster"], 1729);
        Assert.Equal((1024, 1744), ServerTuning.YugabyteSettings(clusterCheck, "yugabyte-cluster"));
        Assert.Equal(10922, ServerTuning.ClusterNodeMemoryCapMb(quick, 32768, 3));
        Assert.Throws<ServerSetupException>(() => ServerTuning.ClusterNodeMemoryCapMb(quick, 6000, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerTuning.ClusterNodeMemoryCapMb(quick, 32768, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerTuning.ClusterNodeMemoryCapMb(quick, 32768, -1));
        Assert.Equal("mssql", Protocol.Dialect("mssql"));
        Assert.Equal("sqlite", Protocol.Dialect("sqlite"));
    }
}
