using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Acta.Verify;

internal sealed class OwnedProvider : IAsyncDisposable
{
    public string Provider { get; }
    public string ConnectionString { get; private set; } = "";
    public string Schema { get; } = "b_" + Guid.NewGuid().ToString("N");

    /// <summary>The Acta storage dialect (<c>pg</c>, <c>mssql</c>, or <c>sqlite</c>) for <see cref="Provider"/>.</summary>
    public string Dialect => Protocol.Dialect(Provider);

    /// <summary>
    /// The schema the trial's ledger is in: <see cref="Schema"/> on a server, and on SQLite, where a trial has a file of its
    /// own, the default prefix the runtime host leaves in place.
    /// </summary>
    public string LedgerSchema => Provider == "sqlite" ? new SqlProviderOptions().Schema : Schema;

    /// <summary>Acta's table or view <paramref name="name"/> as a statement on this trial names it.</summary>
    public string Table(string name) => SchemaQualifier.Qualify(Dialect, LedgerSchema, name);

    private readonly object _workerWindowLock = new();

    /// <summary>
    /// How long past a lease's lapse a live worker of this trial could still have left it unreclaimed: the longest
    /// lease plus heartbeat of any worker that reported its settings. A recovery pass falls due one lease
    /// after the last and a beat takes it, so one is taken within that window; zero until a worker reports.
    /// </summary>
    public TimeSpan ReclaimWindow { get; private set; }

    /// <summary>Records what a worker of this trial resolved, widening <see cref="ReclaimWindow"/> to cover it.</summary>
    public void RecordWorker(WorkerSettings settings)
    {
        lock (_workerWindowLock)
        {
            ReclaimWindow = TimeSpan.FromSeconds(Math.Max(ReclaimWindow.TotalSeconds, settings.LeaseSeconds + settings.HeartbeatSeconds));
        }
    }

    public string? ContainerId { get; private set; }
    public IReadOnlyList<string> ClusterContainerIds => _clusterContainers;
    public IReadOnlyList<string> NodeConnectionStrings => _nodeConnectionStrings;
    public bool IsCluster => Protocol.IsCluster(Provider);

    /// <summary>Every container owned or observed by this provider (all cluster members, else the single container).</summary>
    public IReadOnlyList<string> OwnedContainerIds =>
        _clusterContainers.Count > 0 ? _clusterContainers
        : ContainerId is not null ? [ContainerId]
        : [];

    public string Ownership { get; } = Guid.NewGuid().ToString("N");
    public bool SettingsVerified { get; private set; }
    public bool RetainState { get; set; } = true;

    /// <summary>The run's host disk counters, which a load trial reads over its own span; null outside a suite run.</summary>
    public DiskCounters? Disk { get; init; }

    /// <summary>The share of the memory cap this provider's container took; a container it starts besides takes the same.</summary>
    public double CapShare { get; private set; } = 1;
    private readonly string _stateDirectory;
    private readonly List<OwnedProvider> _trials = [];
    private readonly List<string> _clusterContainers = [];
    private readonly List<string> _nodeConnectionStrings = [];
    private string? _networkId;
    private bool _ownsContainer;
    private bool _ownsDatabase;
    private string? _administrationConnection;
    public bool OwnsDatabaseProcess => _ownsContainer;

    /// <summary>Whether the database lives on an acta-dev Compose server rather than in an owned container.</summary>
    public bool UsesComposeServer { get; private set; }

    /// <summary>
    /// Whether the database lives on a server the operator named by connection string. The run creates and drops its
    /// own database there and changes nothing else: no setting is requested, and the server is never stopped.
    /// </summary>
    public bool UsesExternalServer { get; private set; }

    /// <summary>
    /// The administration connection string of the server the operator named for <paramref name="provider"/>, or null
    /// when a run starts its own. Only PostgreSQL takes one, in <c>ACTA_VERIFY_PG</c>: a login that may create databases.
    /// A plan made while it is set runs PostgreSQL there, and a replay of that plan needs it set again.
    /// </summary>
    internal static string? ExternalServer(string provider) =>
        provider == "pg" && Environment.GetEnvironmentVariable("ACTA_VERIFY_PG") is { Length: > 0 } connection ? connection : null;

    /// <summary>
    /// The Docker VM, the container, and the server settings read back after provisioning, keyed for the run's
    /// environment record; server keys carry the provider as a prefix.
    /// </summary>
    public Dictionary<string, string> ServerSpecs { get; } = new(StringComparer.Ordinal);

    /// <summary>The slowest drain trial this provider measured in the run, in jobs a second; trials inherit it.</summary>
    public double? DrainRate { get; set; }

    /// <summary>The smallest share of its written rate a headline held on this database in the run; later ladders start from it.</summary>
    public double Pace { get; set; } = 1;

    /// <summary>The trial's tag: the name of its state directory.</summary>
    public string Name => Path.GetFileName(_stateDirectory);

    public OwnedProvider(string provider, string stateDirectory)
    {
        Provider = provider;
        _stateDirectory = stateDirectory;
    }

    /// <summary>
    /// Creates the provider's database: a SQLite file, or a fresh database in an owned container sized and configured by
    /// the protocol, or on the acta-dev Compose server when <paramref name="useComposeServer"/> is set, or on the
    /// server <see cref="ExternalServer"/> names when the plan runs PostgreSQL there. A server whose settings read back
    /// other than requested throws <see cref="ServerSetupException"/>.
    /// </summary>
    public async Task ProvisionAsync(RunPlan plan, bool useComposeServer, CancellationToken ct, double capShare = 1)
    {
        CapShare = capShare;
        Directory.CreateDirectory(_stateDirectory);
        if (Provider == "mssql" && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new NotSupportedException("Microsoft.Data.SqlClient requires the managed benchmark build.");
        }
        if (Provider == "sqlite")
        {
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_stateDirectory, "engine.db"),
                DefaultTimeout = 30,
            }.ToString();
            await using var c = await OpenAsync(ct);
            await using var command = c.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
            await command.ExecuteNonQueryAsync(ct);
            await CaptureSettingsAsync(ct);
            return;
        }
        var external =
            plan.UseExternalServer && Provider == "pg"
                ? ExternalServer(Provider)
                    ?? throw new ServerSetupException(
                        "The plan runs pg on an external server; set ACTA_VERIFY_PG to its administration connection string."
                    )
                : null;
        // An external server needs no Docker engine on this machine.
        long vmMemoryBytes = 0;
        if (external is null)
        {
            var vm = (await DockerAsync(["info", "--format", "{{.MemTotal}} {{.NCPU}}"], null, ct)).Trim().Split(' ');
            vmMemoryBytes = long.Parse(vm[0], CultureInfo.InvariantCulture);
            ServerSpecs["docker_vm_memory_bytes"] = vm[0];
            ServerSpecs["docker_vm_cpus"] = vm[1];
        }
        UsesComposeServer = useComposeServer;
        UsesExternalServer = external is not null;
        ServerSpecs[$"{Provider}_server_mode"] =
            external is not null ? "external_server"
            : useComposeServer ? "compose_server"
            : IsCluster ? "owned_cluster"
            : "owned_container";
        Dictionary<string, string> requested;
        if (external is not null)
        {
            ConnectionString = external;
            var host = new NpgsqlConnectionStringBuilder(external).Host ?? "";
            ServerSpecs[$"{Provider}_server_host"] = host;
            if (Environment.GetEnvironmentVariable("ACTA_VERIFY_PG_DESCRIPTION") is { Length: > 0 } description)
            {
                ServerSpecs[$"{Provider}_server_description"] = description;
            }
            Console.WriteLine($"  Using the external {Provider} server {host}; creating isolated database {Schema}.");
            requested = new(StringComparer.Ordinal);
        }
        else if (useComposeServer)
        {
            if (Provider is not ("pg" or "mssql"))
            {
                throw new ServerSetupException(
                    $"--use-compose-servers is only supported for pg and mssql; {Provider} runs in an owned container or cluster."
                );
            }
            var service = Provider == "pg" ? "postgres" : "sqlserver";
            (ContainerId, ConnectionString) = await FindDevServerAsync(Provider, ct)
                ?? throw new ServerSetupException(
                    $"--use-compose-servers needs the single running acta-dev {service} service; none was found."
                );
            Console.WriteLine($"  Using the acta-dev Compose {service}; creating isolated database {Schema}.");
            requested = new(StringComparer.Ordinal);
        }
        else if (IsCluster)
        {
            requested = await StartClusterAsync(plan, ServerTuning.MemoryCapMb(plan, vmMemoryBytes, capShare), ct);
        }
        else
        {
            requested = await StartContainerAsync(plan, ServerTuning.MemoryCapMb(plan, vmMemoryBytes, capShare), ct);
        }
        await CreateDatabaseAsync(plan, ct);
        if (Provider == "mssql")
        {
            foreach (var (name, value) in ServerTuning.SqlServerDatabaseFiles(plan))
            {
                requested[name] = value;
            }
        }
        var readback = await ReadBackAsync(plan, ct);
        foreach (var (name, value) in readback)
        {
            ServerSpecs[$"{Provider}_{name}"] = value;
        }
        if (ServerTuning.Mismatches(requested, readback) is { Length: > 0 } mismatches)
        {
            throw new ServerSetupException(
                $"The {Provider} server read back settings other than requested: {string.Join("; ", mismatches)}."
            );
        }
        await CaptureSettingsAsync(ct);
    }

    /// <summary>
    /// Starts an owned container capped at <paramref name="capMb"/> and configures its server, returning the settings
    /// requested of it as its readback names them.
    /// </summary>
    private async Task<Dictionary<string, string>> StartContainerAsync(RunPlan plan, int capMb, CancellationToken ct)
    {
        var password = "B!" + Guid.NewGuid().ToString("N") + "9z";
        var (image, port) = Provider switch
        {
            "pg" => ("postgres:18", 5432),
            "mssql" => ("mcr.microsoft.com/mssql/server:2022-latest", 1433),
            "cockroach" => ("cockroachdb/cockroach:v26.4.1", 26257),
            "yugabyte" => ("yugabytedb/yugabyte:2026.1.3.1-b6", 5433),
            _ => throw new InvalidOperationException($"Unsupported server provider {Provider}."),
        };
        var environment = Provider switch
        {
            "pg" => new Dictionary<string, string> { ["POSTGRES_PASSWORD"] = password },
            "mssql" => new Dictionary<string, string>
            {
                ["MSSQL_SA_PASSWORD"] = password,
                ["ACCEPT_EULA"] = "Y",
                ["MSSQL_MEMORY_LIMIT_MB"] = capMb.ToString(CultureInfo.InvariantCulture),
            },
            _ => new Dictionary<string, string>(),
        };
        var requested = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["container_memory_mb"] = capMb.ToString(CultureInfo.InvariantCulture),
        };
        var hostPort = ReserveLoopbackPort();
        // An automatically assigned Docker port can change on restart. Pin the owned
        // endpoint so the unchanged worker processes reconnect to the same address.
        List<string> arguments =
        [
            "create",
            "--label",
            $"acta.verify.owner={Ownership}",
            "-p",
            $"127.0.0.1:{hostPort}:{port}",
            "--memory",
            $"{capMb}m",
        ];
        if (Provider == "pg")
        {
            // Parallel plans allocate dynamic shared memory in /dev/shm; Docker's 64 MB default fails them.
            var shmMb = ServerTuning.ShmSizeMb(plan, capMb);
            arguments.AddRange(["--shm-size", $"{shmMb}m"]);
            requested["container_shm_mb"] = shmMb.ToString(CultureInfo.InvariantCulture);
        }
        else if (Provider == "yugabyte")
        {
            var (shmMb, _) = ServerTuning.YugabyteSettings(plan, Provider);
            arguments.AddRange(["--shm-size", $"{shmMb}m", "--hostname", $"yb-{Ownership[..8]}"]);
            requested["container_shm_mb"] = shmMb.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var key in environment.Keys)
        {
            arguments.AddRange(["-e", key]);
        }
        switch (Provider)
        {
            case "pg":
                arguments.AddRange(["--mount", "type=volume,destination=/var/lib/postgresql", image, "postgres"]);
                foreach (var (name, value) in ServerTuning.PostgresFlags(plan, capMb))
                {
                    arguments.AddRange(["-c", $"{name}={value}"]);
                    requested[name] = value;
                }
                requested["autovacuum"] = "on";
                break;
            case "mssql":
                arguments.AddRange(["--mount", "type=volume,destination=/var/opt/mssql", image]);
                // -T3979 drops the Linux-only forced flush, an extra fsync per log write; commits still flush through
                // writethrough, as on Windows SQL Server. The repository's Compose file starts SQL Server the same way.
                arguments.AddRange(["/opt/mssql/bin/sqlservr", $"-T{(int)ServerTuning.Term(plan, "sqlserver", "trace_flag")}"]);
                break;
            case "cockroach":
                var (cacheMb, sqlMb) = ServerTuning.CockroachMemoryMb(plan, capMb);
                arguments.AddRange([
                    "--mount",
                    "type=volume,destination=/cockroach/cockroach-data",
                    image,
                    "start-single-node",
                    "--insecure",
                    $"--cache={cacheMb}MiB",
                    $"--max-sql-memory={sqlMb}MiB",
                ]);
                requested["cache_mb"] = cacheMb.ToString(CultureInfo.InvariantCulture);
                requested["max_sql_memory_mb"] = sqlMb.ToString(CultureInfo.InvariantCulture);
                requested["default_transaction_isolation"] = "read committed";
                requested["synchronous_commit"] = "on";
                break;
            case "yugabyte":
                var (_, maxConnections) = ServerTuning.YugabyteSettings(plan, Provider);
                // The yugabyte image runs as non-root uid 10001 and has no pre-created /home/yugabyte/var directory, so
                // mounting a fresh anonymous volume there fails with permission denied; matching docker-compose.yml,
                // yugabyted stores var in the container writable layer while docker rm -f -v cleans both it and /mnt/disk*.
                arguments.AddRange([
                    image,
                    "bin/yugabyted",
                    "start",
                    "--background=false",
                    "--master_flags=durable_wal_write=true",
                    $"--tserver_flags=ysql_max_connections={maxConnections},durable_wal_write=true",
                ]);
                requested["max_connections"] = maxConnections.ToString(CultureInfo.InvariantCulture);
                requested["durable_wal_write"] = "true";
                requested["default_transaction_isolation"] = "read committed";
                break;
        }
        _ownsContainer = true;
        ContainerId = (await DockerAsync(arguments, environment, ct)).Trim();
        if (ContainerId.Length != 64 || !ContainerId.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("Docker did not return an owned container identity.");
        }
        Console.WriteLine($"  Starting owned {Provider} database container; loopback port {hostPort}.");
        await DockerAsync(["start", ContainerId], null, ct);
        var binding = (await DockerAsync(["port", ContainerId, $"{port}/tcp"], null, ct)).Trim();
        if (int.Parse(binding.Split(':')[^1], CultureInfo.InvariantCulture) != hostPort)
        {
            throw new InvalidOperationException("Owned database endpoint did not match its pinned port.");
        }
        ConnectionString = Provider switch
        {
            "pg" => new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = hostPort,
                Username = "postgres",
                Password = password,
                Database = "postgres",
                Timeout = 2,
            }.ToString(),
            "cockroach" => new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = hostPort,
                Username = "root",
                Database = "defaultdb",
                Timeout = 2,
                Options = "-c default_transaction_isolation=read\\ committed",
            }.ToString(),
            "yugabyte" => new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = hostPort,
                Username = "yugabyte",
                Password = "yugabyte",
                Database = "yugabyte",
                Timeout = 2,
            }.ToString(),
            _ => new SqlConnectionStringBuilder
            {
                DataSource = $"127.0.0.1,{hostPort}",
                UserID = "sa",
                Password = password,
                InitialCatalog = "master",
                TrustServerCertificate = true,
                ConnectTimeout = 2,
                Pooling = true,
            }.ToString(),
        };
        await WaitUntilAcceptingAsync(ct);
        if (Provider == "mssql")
        {
            await ConfigureSqlServerAsync(plan, capMb, requested, ct);
        }
        return requested;
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// Starts an owned three-node cluster on a dedicated labelled bridge network, splitting <paramref name="capMb"/>
    /// evenly across its members, and returns the requested settings for readback verification.
    /// </summary>
    private async Task<Dictionary<string, string>> StartClusterAsync(RunPlan plan, int capMb, CancellationToken ct)
    {
        const int nodeCount = 3;
        var nodeCapMb = ServerTuning.ClusterNodeMemoryCapMb(plan, capMb, nodeCount);
        _ownsContainer = true;
        _networkId = (
            await DockerAsync(
                ["network", "create", "--label", $"acta.verify.owner={Ownership}", $"acta-verify-{Ownership[..12]}"],
                null,
                ct
            )
        ).Trim();
        return Protocol.IsCockroach(Provider)
            ? await StartCockroachClusterAsync(plan, nodeCapMb, nodeCount, ct)
            : await StartYugabyteClusterAsync(plan, nodeCapMb, nodeCount, ct);
    }

    private async Task<Dictionary<string, string>> StartCockroachClusterAsync(
        RunPlan plan,
        int nodeCapMb,
        int nodeCount,
        CancellationToken ct
    )
    {
        var (cacheMb, sqlMb) = ServerTuning.CockroachMemoryMb(plan, nodeCapMb);
        var names = Enumerable.Range(1, nodeCount).Select(i => $"crdb-{Ownership[..8]}-n{i}").ToArray();
        var join = string.Join(',', names);
        List<int> hostPorts = [];
        Console.WriteLine($"  Starting owned {nodeCount}-node {Provider} cluster ({nodeCapMb} MB/node).");
        for (var i = 0; i < names.Length; i++)
        {
            var hostPort = ReserveLoopbackPort();
            var id = (
                await DockerAsync(
                    [
                        "create",
                        "--label",
                        $"acta.verify.owner={Ownership}",
                        "--network",
                        _networkId!,
                        "--name",
                        names[i],
                        "--hostname",
                        names[i],
                        "-p",
                        $"127.0.0.1:{hostPort}:26257",
                        "--memory",
                        $"{nodeCapMb}m",
                        "--mount",
                        "type=volume,destination=/cockroach/cockroach-data",
                        "cockroachdb/cockroach:v26.4.1",
                        "start",
                        "--insecure",
                        $"--advertise-addr={names[i]}",
                        $"--join={join}",
                        $"--cache={cacheMb}MiB",
                        $"--max-sql-memory={sqlMb}MiB",
                    ],
                    null,
                    ct
                )
            ).Trim();
            if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            {
                throw new InvalidOperationException("Docker did not return an owned cluster container identity.");
            }
            _clusterContainers.Add(id);
            ContainerId ??= id;
            Console.WriteLine($"  Starting owned {Provider} member {i + 1}/{nodeCount}; loopback port {hostPort}.");
            await DockerAsync(["start", id], null, ct);
            var binding = (await DockerAsync(["port", id, "26257/tcp"], null, ct)).Trim();
            if (int.Parse(binding.Split(':')[^1], CultureInfo.InvariantCulture) != hostPort)
            {
                throw new InvalidOperationException("Owned cluster endpoint did not match its pinned port.");
            }
            hostPorts.Add(hostPort);
            _nodeConnectionStrings.Add(
                new NpgsqlConnectionStringBuilder
                {
                    Host = "127.0.0.1",
                    Port = hostPort,
                    Username = "root",
                    Database = "defaultdb",
                    Timeout = 2,
                    Options = "-c default_transaction_isolation=read\\ committed",
                }.ToString()
            );
        }
        await InitializeCockroachClusterAsync(_clusterContainers[0], ct);
        for (var i = 0; i < _nodeConnectionStrings.Count; i++)
        {
            await WaitUntilDirectAcceptingAsync(_nodeConnectionStrings[i], $"{Provider} n{i + 1}", ct);
        }
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = string.Join(',', hostPorts.Select(p => $"127.0.0.1:{p}")),
            Username = "root",
            Database = "defaultdb",
            Timeout = 2,
            LoadBalanceHosts = true,
            Options = "-c default_transaction_isolation=read\\ committed",
        }.ToString();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cluster_nodes"] = nodeCount.ToString(CultureInfo.InvariantCulture),
            ["container_memory_mb"] = nodeCapMb.ToString(CultureInfo.InvariantCulture),
            ["cache_mb"] = cacheMb.ToString(CultureInfo.InvariantCulture),
            ["max_sql_memory_mb"] = sqlMb.ToString(CultureInfo.InvariantCulture),
            ["default_transaction_isolation"] = "read committed",
            ["synchronous_commit"] = "on",
        };
    }

    private static async Task InitializeCockroachClusterAsync(string firstContainerId, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await DockerAsync(
                    [
                        "exec",
                        firstContainerId,
                        "sh",
                        "-c",
                        "./cockroach init --insecure --host=localhost:26257 2>/dev/null; curl -fsS http://localhost:8080/health?ready=1",
                    ],
                    null,
                    ct
                );
                return;
            }
            catch (InvalidOperationException) when (deadline.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(1000, ct);
            }
        }
    }

    private async Task<Dictionary<string, string>> StartYugabyteClusterAsync(
        RunPlan plan,
        int nodeCapMb,
        int nodeCount,
        CancellationToken ct
    )
    {
        var (shmMb, maxConnections) = ServerTuning.YugabyteSettings(plan, Provider);
        var names = Enumerable.Range(1, nodeCount).Select(i => $"yb-{Ownership[..8]}-n{i}").ToArray();
        List<int> hostPorts = [];
        Console.WriteLine($"  Starting owned {nodeCount}-node {Provider} cluster ({nodeCapMb} MB/node).");
        for (var i = 0; i < names.Length; i++)
        {
            var hostPort = ReserveLoopbackPort();
            // One node joins at a time: concurrent joins contend on master addition and exit (docker-compose.yml).
            List<string> arguments =
            [
                "create",
                "--label",
                $"acta.verify.owner={Ownership}",
                "--network",
                _networkId!,
                "--name",
                names[i],
                "--hostname",
                names[i],
                "-p",
                $"127.0.0.1:{hostPort}:5433",
                "--memory",
                $"{nodeCapMb}m",
                "--shm-size",
                $"{shmMb}m",
                "yugabytedb/yugabyte:2026.1.3.1-b6",
                "bin/yugabyted",
                "start",
                "--background=false",
            ];
            if (i > 0)
            {
                arguments.Add($"--join={names[0]}");
            }
            arguments.AddRange([
                "--master_flags=durable_wal_write=true",
                $"--tserver_flags=ysql_max_connections={maxConnections},durable_wal_write=true",
            ]);
            var id = (await DockerAsync(arguments, null, ct)).Trim();
            if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            {
                throw new InvalidOperationException("Docker did not return an owned cluster container identity.");
            }
            _clusterContainers.Add(id);
            ContainerId ??= id;
            Console.WriteLine($"  Starting owned {Provider} member {i + 1}/{nodeCount}; loopback port {hostPort}.");
            await DockerAsync(["start", id], null, ct);
            var binding = (await DockerAsync(["port", id, "5433/tcp"], null, ct)).Trim();
            if (int.Parse(binding.Split(':')[^1], CultureInfo.InvariantCulture) != hostPort)
            {
                throw new InvalidOperationException("Owned cluster endpoint did not match its pinned port.");
            }
            hostPorts.Add(hostPort);
            var nodeConnection = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = hostPort,
                Username = "yugabyte",
                Password = "yugabyte",
                Database = "yugabyte",
                Timeout = 2,
            }.ToString();
            _nodeConnectionStrings.Add(nodeConnection);
            await WaitUntilDirectAcceptingAsync(nodeConnection, $"{Provider} n{i + 1}", ct);
        }
        await WaitForYugabyteServersAsync(_nodeConnectionStrings[0], nodeCount, ct);
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = string.Join(',', hostPorts.Select(p => $"127.0.0.1:{p}")),
            Username = "yugabyte",
            Password = "yugabyte",
            Database = "yugabyte",
            Timeout = 2,
            LoadBalanceHosts = true,
        }.ToString();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cluster_nodes"] = nodeCount.ToString(CultureInfo.InvariantCulture),
            ["container_memory_mb"] = nodeCapMb.ToString(CultureInfo.InvariantCulture),
            ["container_shm_mb"] = shmMb.ToString(CultureInfo.InvariantCulture),
            ["max_connections"] = maxConnections.ToString(CultureInfo.InvariantCulture),
            ["durable_wal_write"] = "true",
            ["default_transaction_isolation"] = "read committed",
        };
    }

    private async Task WaitForYugabyteServersAsync(string connectionString, int expectedCount, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var connection = await OpenDirectAsync(connectionString, ct, pooling: false);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM yb_servers();";
                var count = Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (count >= expectedCount)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is DbException or TimeoutException or SocketException or IOException) { }
            if (deadline.Elapsed >= TimeSpan.FromSeconds(60))
            {
                throw new TimeoutException($"Timed out waiting for {expectedCount} YugabyteDB servers to join.");
            }
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// Applies the protocol's SQL Server settings and tempdb files, then restarts the container once, since
    /// memory-optimized tempdb metadata takes effect only at startup.
    /// </summary>
    private async Task ConfigureSqlServerAsync(RunPlan plan, int capMb, Dictionary<string, string> requested, CancellationToken ct)
    {
        int cpus;
        await using (var c = await OpenAsync(ct, pooling: false))
        {
            await using (var read = c.CreateCommand())
            {
                read.CommandText = "SELECT cpu_count FROM sys.dm_os_sys_info;";
                cpus = Convert.ToInt32(await read.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            var settings = ServerTuning.SqlServerSettings(plan, capMb, cpus);
            foreach (var (name, value) in settings)
            {
                requested[name] = value;
            }
            var tempdbMetadata = settings["memory_optimized_tempdb_metadata"] == "1" ? "ON" : "OFF";
            await using (var configure = c.CreateCommand())
            {
                configure.CommandText = $"""
                    EXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;
                    EXEC sys.sp_configure N'max server memory (MB)', {settings["max_server_memory_mb"]};
                    EXEC sys.sp_configure N'max degree of parallelism', {settings["max_degree_of_parallelism"]};
                    EXEC sys.sp_configure N'cost threshold for parallelism', {settings["cost_threshold_for_parallelism"]};
                    EXEC sys.sp_configure N'optimize for ad hoc workloads', {settings["optimize_for_ad_hoc_workloads"]};
                    RECONFIGURE;
                    ALTER SERVER CONFIGURATION SET MEMORY_OPTIMIZED TEMPDB_METADATA = {tempdbMetadata};
                    """;
                await configure.ExecuteNonQueryAsync(ct);
            }
        }
        // A first start accepts connections before its setup has added every tempdb file, so the layout is sized,
        // applied by a restart and read again until it holds; a file setup added late shows up after the restart.
        for (var attempt = 1; ; attempt++)
        {
            await using (var c = await OpenAsync(ct, pooling: false))
            {
                await SizeFilesAsync(
                    c,
                    "tempdb",
                    ServerTuning.TempdbDataFiles(plan, cpus),
                    (Term("tempdb_data_file_mb"), Term("tempdb_data_growth_mb")),
                    (Term("tempdb_log_mb"), Term("tempdb_log_growth_mb")),
                    ct
                );
            }
            await VerifyOwnershipAsync(ContainerId, ct);
            Console.WriteLine($"  Restarting owned {Provider} database container to apply its settings.");
            await DockerAsync(["restart", "--time", "60", ContainerId!], null, ct);
            await WaitUntilAcceptingAsync(ct);
            await using var check = await OpenAsync(ct, pooling: false);
            var (data, log) = await FileLayoutAsync(check, "tempdb", ct);
            if (attempt == 3 || (data == requested["tempdb_data_files"] && log == requested["tempdb_log_files"]))
            {
                return;
            }
        }

        int Term(string name) => (int)ServerTuning.Term(plan, "sqlserver", name);
    }

    /// <summary>A database's live data and log files as <see cref="ServerTuning.Files"/> describes them.</summary>
    private static async Task<(string Data, string Log)> FileLayoutAsync(DbConnection c, string database, CancellationToken ct)
    {
        List<(long, long, bool)> data = [];
        List<(long, long, bool)> log = [];
        await using var read = c.CreateCommand();
        read.CommandText =
            $"SELECT type_desc, CAST(size AS bigint) / 128, CAST(growth AS bigint), is_percent_growth FROM [{database}].sys.database_files;";
        await using var reader = await read.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var percent = reader.GetBoolean(3);
            (reader.GetString(0) == "LOG" ? log : data).Add(
                (reader.GetInt64(1), percent ? reader.GetInt64(2) : reader.GetInt64(2) / 128, percent)
            );
        }
        return (ServerTuning.Files(data), ServerTuning.Files(log));
    }

    /// <summary>
    /// Gives <paramref name="database"/> <paramref name="dataFiles"/> data files and its log file the sizes and fixed MB
    /// growths named, adding data files beside its first one and removing any beyond the count. A file already larger keeps its size.
    /// </summary>
    private static async Task SizeFilesAsync(
        DbConnection c,
        string database,
        int dataFiles,
        (int Mb, int GrowthMb) data,
        (int Mb, int GrowthMb) log,
        CancellationToken ct
    )
    {
        List<(string Name, bool Log, long Mb, string Path)> files = [];
        await using (var read = c.CreateCommand())
        {
            // sys.master_files holds the files a database starts with. A first start of SQL Server on Linux runs with one
            // tempdb data file while the files its setup configured wait there for the next start.
            read.CommandText =
                $"SELECT name, type_desc, CAST(size AS bigint) / 128, physical_name FROM sys.master_files WHERE database_id = DB_ID(N'{database}') ORDER BY file_id;";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                files.Add((reader.GetString(0), reader.GetString(1) == "LOG", reader.GetInt64(2), reader.GetString(3)));
            }
        }
        var rows = files.Where(f => !f.Log).ToArray();
        List<string> statements = [];
        foreach (var file in rows.Take(dataFiles).Concat(files.Where(f => f.Log)))
        {
            var (mb, growthMb) = file.Log ? log : data;
            statements.Add(
                $"ALTER DATABASE [{database}] MODIFY FILE (NAME = N'{file.Name}'{(file.Mb < mb ? $", SIZE = {mb}MB" : "")}, FILEGROWTH = {growthMb}MB);"
            );
        }
        var directory = rows[0].Path[..(rows[0].Path.LastIndexOfAny(['/', '\\']) + 1)];
        for (var n = rows.Length + 1; n <= dataFiles; n++)
        {
            statements.Add(
                $"ALTER DATABASE [{database}] ADD FILE (NAME = N'acta_verify_data{n}', FILENAME = N'{directory}acta_verify_data{n}.ndf', SIZE = {data.Mb}MB, FILEGROWTH = {data.GrowthMb}MB);"
            );
        }
        // A data file beyond the count is emptied and removed; one SQL Server has not opened yet only needs removing.
        foreach (var file in rows.Skip(dataFiles))
        {
            statements.Add(
                $"IF EXISTS (SELECT 1 FROM [{database}].sys.database_files WHERE name = N'{file.Name}') EXEC (N'USE [{database}]; DBCC SHRINKFILE (N''{file.Name}'', EMPTYFILE) WITH NO_INFOMSGS;');"
            );
            statements.Add($"ALTER DATABASE [{database}] REMOVE FILE [{file.Name}];");
        }
        await using var size = c.CreateCommand();
        size.CommandText = string.Join("\n", statements);
        size.CommandTimeout = 600;
        await size.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Reads back the container's memory limits and the server settings the protocol sets, as
    /// <see cref="ServerTuning"/> names them, plus the server's visible CPUs and memory for the record.
    /// </summary>
    private async Task<Dictionary<string, string>> ReadBackAsync(RunPlan plan, CancellationToken ct)
    {
        var readback = new Dictionary<string, string>(StringComparer.Ordinal);
        var containers = OwnedContainerIds;
        // An external server has no container to inspect; its settings below are read over SQL alone.
        if (ContainerId is not null)
        {
            readback["container_image_digest"] = (await DockerAsync(["inspect", "--format", "{{.Image}}", ContainerId], null, ct)).Trim();
            if (IsCluster)
            {
                readback["cluster_nodes"] = _clusterContainers.Count.ToString(CultureInfo.InvariantCulture);
            }
            var memoryValues = new HashSet<string>(StringComparer.Ordinal);
            var shmValues = new HashSet<string>(StringComparer.Ordinal);
            foreach (var containerId in containers)
            {
                var limits = (
                    await DockerAsync(["inspect", "--format", "{{.HostConfig.Memory}} {{.HostConfig.ShmSize}}", containerId], null, ct)
                )
                    .Trim()
                    .Split(' ');
                var memoryBytes = long.Parse(limits[0], CultureInfo.InvariantCulture);
                memoryValues.Add(memoryBytes == 0 ? "unlimited" : (memoryBytes / 1048576).ToString(CultureInfo.InvariantCulture));
                shmValues.Add((long.Parse(limits[1], CultureInfo.InvariantCulture) / 1048576).ToString(CultureInfo.InvariantCulture));
            }
            readback["container_memory_mb"] = memoryValues.Count == 1 ? memoryValues.First() : string.Join(",", memoryValues);
            if (Provider == "pg" || Protocol.IsYugabyte(Provider))
            {
                readback["container_shm_mb"] = shmValues.Count == 1 ? shmValues.First() : string.Join(",", shmValues);
            }
        }
        await using var c = await OpenAsync(ct);
        if (Provider == "pg")
        {
            foreach (var name in ServerTuning.PostgresFlags(plan, 0).Keys.Append("autovacuum"))
            {
                await using var show = c.CreateCommand();
                // Sizes read back in MB, the unit the flags are set in; SHOW would print 8GB for 8192MB.
                show.CommandText = name is "max_connections" or "autovacuum"
                    ? $"SHOW {name};"
                    : $"SELECT (pg_size_bytes(current_setting('{name}')) / 1048576)::text || 'MB';";
                readback[name] = Convert.ToString(await show.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)!;
            }
            return readback;
        }
        if (Protocol.IsCockroach(Provider))
        {
            foreach (var (key, prefix) in new[] { ("cache_mb", "--cache="), ("max_sql_memory_mb", "--max-sql-memory=") })
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                foreach (var containerId in containers)
                {
                    var args = (await DockerAsync(["inspect", "--format", "{{range .Args}}{{.}}\n{{end}}", containerId], null, ct)).Split(
                        ['\r', '\n'],
                        StringSplitOptions.RemoveEmptyEntries
                    );
                    var arg = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal));
                    found.Add(arg is not null ? arg[prefix.Length..].Replace("MiB", "", StringComparison.Ordinal) : "missing");
                }
                readback[key] = found.Count == 1 ? found.First() : string.Join(",", found);
            }
            foreach (var name in new[] { "default_transaction_isolation", "synchronous_commit" })
            {
                readback[name] = await ReadSqlAcrossNodesAsync(c, $"SHOW {name};", ct);
            }
            return readback;
        }
        if (Protocol.IsYugabyte(Provider))
        {
            foreach (var name in new[] { "max_connections", "default_transaction_isolation" })
            {
                readback[name] = await ReadSqlAcrossNodesAsync(c, $"SHOW {name};", ct);
            }
            var walFlags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var containerId in containers)
            {
                walFlags.Add(await ReadYugabyteFlagAsync(containerId, "durable_wal_write", ct));
            }
            readback["durable_wal_write"] = walFlags.Count == 1 ? walFlags.First() : string.Join(",", walFlags);
            return readback;
        }
        var flag = (int)ServerTuning.Term(plan, "sqlserver", "trace_flag");
        foreach (
            var (name, query) in new[]
            {
                ("max_server_memory_mb", "SELECT value_in_use FROM sys.configurations WHERE name = N'max server memory (MB)';"),
                ("max_degree_of_parallelism", "SELECT value_in_use FROM sys.configurations WHERE name = N'max degree of parallelism';"),
                (
                    "cost_threshold_for_parallelism",
                    "SELECT value_in_use FROM sys.configurations WHERE name = N'cost threshold for parallelism';"
                ),
                (
                    "optimize_for_ad_hoc_workloads",
                    "SELECT value_in_use FROM sys.configurations WHERE name = N'optimize for ad hoc workloads';"
                ),
                ("memory_optimized_tempdb_metadata", "SELECT SERVERPROPERTY('IsTempDbMetadataMemoryOptimized');"),
                ("cpu_count", "SELECT cpu_count FROM sys.dm_os_sys_info;"),
                ("physical_memory_mb", "SELECT physical_memory_kb / 1024 FROM sys.dm_os_sys_info;"),
            }
        )
        {
            await using var read = c.CreateCommand();
            read.CommandText = query;
            readback[name] = Convert.ToString(await read.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)!;
        }
        await using (var trace = c.CreateCommand())
        {
            trace.CommandText = $"DBCC TRACESTATUS({flag}) WITH NO_INFOMSGS;";
            await using var reader = await trace.ExecuteReaderAsync(ct);
            readback[$"trace_flag_{flag}"] =
                await reader.ReadAsync(ct) && Convert.ToInt32(reader["Global"], CultureInfo.InvariantCulture) == 1 ? "on" : "off";
        }
        foreach (var (prefix, database) in new[] { ("tempdb", "tempdb"), ("database", Schema) })
        {
            (readback[$"{prefix}_data_files"], readback[$"{prefix}_log_files"]) = await FileLayoutAsync(c, database, ct);
        }
        return readback;
    }

    /// <summary>Waits until the database accepts a fresh connection, for at most 120 seconds.</summary>
    private Task WaitUntilAcceptingAsync(CancellationToken ct) => WaitUntilDirectAcceptingAsync(ConnectionString, Provider, ct);

    private async Task WaitUntilDirectAcceptingAsync(string connectionString, string label, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        var nextProgress = 5.0;
        while (true)
        {
            try
            {
                await using var connection = await OpenDirectAsync(connectionString, ct, pooling: false);
                await using var probe = connection.CreateCommand();
                probe.CommandText = "SELECT 1";
                await probe.ExecuteScalarAsync(ct);
                return;
            }
            catch (Exception ex)
                when (ex is DbException or TimeoutException or SocketException or IOException
                    && deadline.Elapsed < TimeSpan.FromSeconds(120)
                )
            {
                if (deadline.Elapsed.TotalSeconds >= nextProgress)
                {
                    Console.WriteLine($"  Waiting for owned {label} database | {deadline.Elapsed.TotalSeconds:F0}s");
                    nextProgress += 5;
                }
                await Task.Delay(500, ct);
            }
        }
    }

    /// <summary>The single running acta-dev compose server for a provider, with an administration connection string.</summary>
    private static async Task<(string Id, string ConnectionString)?> FindDevServerAsync(string provider, CancellationToken ct)
    {
        var service = provider == "pg" ? "postgres" : "sqlserver";
        var candidates = (
            await DockerAsync(
                [
                    "ps",
                    "--filter",
                    "label=com.docker.compose.project=acta-dev",
                    "--filter",
                    $"label=com.docker.compose.service={service}",
                    "--format",
                    "{{.ID}}",
                ],
                null,
                ct
            )
        ).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (candidates.Length != 1)
        {
            return null;
        }
        var id = (await DockerAsync(["inspect", "--format", "{{.Id}}", candidates[0]], null, ct)).Trim();
        using var env = JsonDocument.Parse(await DockerAsync(["inspect", "--format", "{{json .Config.Env}}", id], null, ct));
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in env.RootElement.EnumerateArray())
        {
            var pair = entry.GetString()!.Split('=', 2);
            if (pair.Length == 2)
            {
                values[pair[0]] = pair[1];
            }
        }
        var port = provider == "pg" ? 5432 : 1433;
        var bindings = (await DockerAsync(["port", id, $"{port}/tcp"], null, ct))
            .Trim()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var loopback = bindings.SingleOrDefault(b => b.StartsWith("127.0.0.1:", StringComparison.Ordinal));
        if (loopback is null)
        {
            return null;
        }
        var hostPort = int.Parse(loopback.Split(':')[^1], CultureInfo.InvariantCulture);
        var passwordKey = provider == "pg" ? "POSTGRES_PASSWORD" : "MSSQL_SA_PASSWORD";
        if (!values.TryGetValue(passwordKey, out var password))
        {
            return null;
        }
        return (
            id,
            provider == "pg"
                ? new NpgsqlConnectionStringBuilder
                {
                    Host = "127.0.0.1",
                    Port = hostPort,
                    Username = values.GetValueOrDefault("POSTGRES_USER", "postgres"),
                    Password = password,
                    Database = "postgres",
                    Timeout = 5,
                }.ToString()
                : new SqlConnectionStringBuilder
                {
                    DataSource = $"127.0.0.1,{hostPort}",
                    UserID = "sa",
                    Password = password,
                    InitialCatalog = "master",
                    TrustServerCertificate = true,
                    ConnectTimeout = 5,
                }.ToString()
        );
    }

    /// <summary>Creates the run's database carrying the ownership marker; on SQL Server its files are presized with fixed growth.</summary>
    private async Task CreateDatabaseAsync(RunPlan plan, CancellationToken ct)
    {
        _administrationConnection = ConnectionString;
        await using var c = await OpenAsync(ct);
        await using var command = c.CreateCommand();
        // Read-committed snapshot is switched on as EF Core's database creator does, in the creating batch, while no other
        // session is in the database: the readers here take one statement as one snapshot, which on SQL Server only that
        // option gives, and an install never switches a database it did not create.
        command.CommandText = Protocol.IsPostgresProtocol(Provider)
            ? $"CREATE DATABASE \"{Schema}\";"
            : $"CREATE DATABASE [{Schema}]; EXEC (N'ALTER DATABASE [{Schema}] SET READ_COMMITTED_SNAPSHOT ON'); EXEC (N'ALTER DATABASE [{Schema}] SET RECOVERY SIMPLE');";
        await command.ExecuteNonQueryAsync(ct);
        if (Provider == "mssql")
        {
            await SizeFilesAsync(
                c,
                Schema,
                1,
                ((int)ServerTuning.Database(plan, "data_mb"), (int)ServerTuning.Database(plan, "data_growth_mb")),
                ((int)ServerTuning.Database(plan, "log_mb"), (int)ServerTuning.Database(plan, "log_growth_mb")),
                ct
            );
        }
        // The run's workers and calls log in within the drivers' default 15 s, as an application's do; the short
        // administration timeout only paces the wait for a starting server, and a worker started under chaos load
        // needs longer.
        ConnectionString = Protocol.IsPostgresProtocol(Provider)
            ? new NpgsqlConnectionStringBuilder(ConnectionString) { Database = Schema, Timeout = 15 }.ToString()
            : new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = Schema, ConnectTimeout = 15 }.ToString();
        for (var i = 0; i < _nodeConnectionStrings.Count; i++)
        {
            _nodeConnectionStrings[i] = new NpgsqlConnectionStringBuilder(_nodeConnectionStrings[i])
            {
                Database = Schema,
                Timeout = 15,
            }.ToString();
        }
        if (IsCluster)
        {
            // Ensure catalog metadata for the freshly created database has propagated to every cluster member.
            for (var i = 0; i < _nodeConnectionStrings.Count; i++)
            {
                await WaitUntilDirectAcceptingAsync(_nodeConnectionStrings[i], $"{Provider} n{i + 1} ({Schema})", ct);
            }
        }
        await using var database = await OpenAsync(ct);
        await using var marker = database.CreateCommand();
        marker.CommandText = Protocol.IsPostgresProtocol(Provider)
            ? $"COMMENT ON DATABASE \"{Schema}\" IS 'acta.verify.owner={Ownership}';"
            : $"EXEC sys.sp_addextendedproperty @name=N'acta.verify.owner', @value=N'{Ownership}';";
        await marker.ExecuteNonQueryAsync(ct);
        _ownsDatabase = true;
    }

    private async Task DropOwnedDatabaseAsync(CancellationToken ct)
    {
        await using (var database = await OpenAsync(ct, pooling: false))
        await using (var marker = database.CreateCommand())
        {
            marker.CommandText = Protocol.IsPostgresProtocol(Provider)
                ? "SELECT shobj_description(oid, 'pg_database') FROM pg_database WHERE datname=current_database();"
                : "SELECT CAST(value AS nvarchar(100)) FROM sys.extended_properties WHERE class=0 AND name=N'acta.verify.owner';";
            var expected = Protocol.IsPostgresProtocol(Provider) ? "acta.verify.owner=" + Ownership : Ownership;
            if (
                !string.Equals(
                    Convert.ToString(await marker.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture),
                    expected,
                    StringComparison.Ordinal
                )
            )
            {
                throw new InvalidOperationException("Database ownership marker mismatch; cleanup refused.");
            }
        }
        if (Protocol.IsPostgresProtocol(Provider))
        {
            NpgsqlConnection.ClearAllPools();
        }
        var saved = ConnectionString;
        ConnectionString = _administrationConnection!;
        try
        {
            await using var admin = await OpenAsync(ct, pooling: false);
            if (Protocol.IsYugabyte(Provider))
            {
                await using var terminate = admin.CreateCommand();
                terminate.CommandText =
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid();";
                var dbParam = terminate.CreateParameter();
                dbParam.ParameterName = "@db";
                dbParam.Value = Schema;
                terminate.Parameters.Add(dbParam);
                await terminate.ExecuteNonQueryAsync(ct);
            }
            await using var drop = admin.CreateCommand();
            drop.CommandText =
                Protocol.IsCockroach(Provider) ? $"DROP DATABASE \"{Schema}\" CASCADE;"
                : Protocol.IsYugabyte(Provider) ? $"DROP DATABASE \"{Schema}\";"
                : Provider == "pg" ? $"DROP DATABASE \"{Schema}\" WITH (FORCE);"
                : $"ALTER DATABASE [{Schema}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Schema}];";
            await drop.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            ConnectionString = saved;
        }
    }

    public async Task<Dictionary<string, string>> CaptureSettingsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["provider"] = Provider, ["schema"] = LedgerSchema };
        settings["provisioning"] =
            Provider == "sqlite" ? "owned_sqlite_file"
            : UsesExternalServer ? "external_server_owned_database"
            : UsesComposeServer ? "existing_acta_docker_owned_database"
            : IsCluster ? "owned_cluster_and_database"
            : "owned_container_and_database";
        settings["owned_database"] =
            _ownsDatabase ? Schema
            : Provider == "sqlite" ? "main"
            : "trial_in_run_database";
        if (ContainerId is not null)
        {
            settings["container_id"] = ContainerId;
            if (IsCluster)
            {
                settings["cluster_nodes"] = _clusterContainers.Count.ToString(CultureInfo.InvariantCulture);
                settings["container_ids"] = string.Join(" ", _clusterContainers);
            }
            settings["container_image_digest"] = (await DockerAsync(["inspect", "--format", "{{.Image}}", ContainerId], null, ct)).Trim();
            List<string> volumes = [];
            foreach (var containerId in OwnedContainerIds)
            {
                var mounted = (
                    await DockerAsync(
                        ["inspect", "--format", "{{range .Mounts}}{{if eq .Type \"volume\"}}{{.Name}} {{end}}{{end}}", containerId],
                        null,
                        ct
                    )
                ).Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                volumes.AddRange(mounted);
            }
            settings["persistent_volumes"] = string.Join(' ', volumes);
        }
        (string Name, string Query)[] settingQueries =
            Provider == "sqlite"
                ?
                [
                    ("journal_mode", "PRAGMA journal_mode;"),
                    ("synchronous", "PRAGMA synchronous;"),
                    ("version", "SELECT sqlite_version();"),
                ]
            : Provider == "pg"
                ?
                [
                    ("fsync", "SHOW fsync;"),
                    ("full_page_writes", "SHOW full_page_writes;"),
                    ("synchronous_commit", "SHOW synchronous_commit;"),
                    ("version", "SELECT version();"),
                ]
            : Protocol.IsCockroach(Provider)
                ?
                [
                    ("synchronous_commit", "SHOW synchronous_commit;"),
                    ("default_transaction_isolation", "SHOW default_transaction_isolation;"),
                    ("version", "SELECT version();"),
                ]
            : Protocol.IsYugabyte(Provider)
                ? [("default_transaction_isolation", "SHOW default_transaction_isolation;"), ("version", "SELECT version();")]
            :
            [
                ("delayed_durability", "SELECT delayed_durability_desc FROM sys.databases WHERE name=DB_NAME();"),
                (
                    "read_committed_snapshot",
                    "SELECT CASE is_read_committed_snapshot_on WHEN 1 THEN 'ON' ELSE 'OFF' END FROM sys.databases WHERE name=DB_NAME();"
                ),
                ("recovery_model", "SELECT recovery_model_desc FROM sys.databases WHERE name=DB_NAME();"),
                ("version", "SELECT @@VERSION;"),
            ];
        foreach (var (name, query) in settingQueries)
        {
            settings[name] = await ReadSqlAcrossNodesAsync(c, query, ct);
        }
        if (Protocol.IsYugabyte(Provider) && OwnedContainerIds.Count > 0)
        {
            var walFlags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var containerId in OwnedContainerIds)
            {
                walFlags.Add(await ReadYugabyteFlagAsync(containerId, "durable_wal_write", ct));
            }
            settings["durable_wal_write"] = walFlags.Count == 1 ? walFlags.First() : string.Join(",", walFlags);
        }
        SettingsVerified =
            Provider == "sqlite" ? settings["journal_mode"] == "wal" && settings["synchronous"] == "2"
            : Provider == "pg" ? settings["fsync"] == "on" && settings["full_page_writes"] == "on" && settings["synchronous_commit"] == "on"
            : Protocol.IsCockroach(Provider)
                ? settings["synchronous_commit"] == "on" && settings["default_transaction_isolation"] == "read committed"
            : Protocol.IsYugabyte(Provider)
                ? settings.GetValueOrDefault("durable_wal_write") == "true" && settings["default_transaction_isolation"] == "read committed"
            : settings["delayed_durability"] == "DISABLED" && settings["read_committed_snapshot"] == "ON";
        return settings;
    }

    private async Task<string> ReadSqlAcrossNodesAsync(DbConnection fallback, string query, CancellationToken ct)
    {
        if (!IsCluster || _nodeConnectionStrings.Count == 0)
        {
            await using var command = fallback.CreateCommand();
            command.CommandText = query;
            return Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "unavailable";
        }
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in _nodeConnectionStrings)
        {
            values.Add(await ReadSqlScalarDirectAsync(node, query, ct));
        }
        return values.Count == 1 ? values.First() : string.Join(",", values);
    }

    private async Task<string> ReadSqlScalarDirectAsync(string nodeConnectionString, string query, CancellationToken ct)
    {
        await using var connection = await OpenDirectAsync(nodeConnectionString, ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "unavailable";
    }

    private static async Task<string> ReadYugabyteFlagAsync(string containerId, string flagName, CancellationToken ct)
    {
        var output = await DockerAsync(["exec", containerId, "sh", "-c", "curl -fsS \"http://$(hostname):9000/varz?raw\""], null, ct);
        var prefix = $"--{flagName}=";
        return
            output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))
                is { } match
            ? match[prefix.Length..].Trim()
            : "unavailable";
    }

    /// <summary>The trials created since the last call, which the ledger validation of their case reads.</summary>
    public OwnedProvider[] TakeTrials()
    {
        var trials = _trials.ToArray();
        _trials.Clear();
        return trials;
    }

    public OwnedProvider Trial(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        var trial = new OwnedProvider(Provider, stateDirectory)
        {
            ContainerId = ContainerId,
            ConnectionString =
                Provider == "sqlite"
                    ? new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(stateDirectory, "engine.db"),
                        DefaultTimeout = 30,
                    }.ToString()
                    : ConnectionString,
            SettingsVerified = SettingsVerified,
            DrainRate = DrainRate,
            UsesComposeServer = UsesComposeServer,
            UsesExternalServer = UsesExternalServer,
        };
        trial._clusterContainers.AddRange(_clusterContainers);
        trial._nodeConnectionStrings.AddRange(_nodeConnectionStrings);
        _trials.Add(trial);
        return trial;
    }

    /// <summary>
    /// Drops this trial's schema, or deletes its SQLite file, once its result is recorded. A file a worker still holds
    /// stays for the provider's cleanup.
    /// </summary>
    public async Task DropAsync(CancellationToken ct)
    {
        if (Provider == "sqlite")
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { "engine.db", "engine.db-wal", "engine.db-shm" })
            {
                try
                {
                    File.Delete(Path.Combine(_stateDirectory, file));
                }
                catch (IOException) { }
            }
            return;
        }
        await using var c = await OpenAsync(ct);
        await using var command = c.CreateCommand();
        command.CommandTimeout = 600;
        command.CommandText = Protocol.IsPostgresProtocol(Provider)
            ? $"DROP SCHEMA IF EXISTS \"{Schema}\" CASCADE;"
            : DropSqlServerSchema.Replace("{schema}", Schema, StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync(ct);
    }

    // SQL Server has no DROP SCHEMA ... CASCADE. Routines go first, since they pin the table types in their
    // signatures, then foreign keys, views, tables, sequences and types, then the schema. Acta's own drop does the same.
    private const string DropSqlServerSchema = """
        DECLARE @sql NVARCHAR(MAX) = N'';
        SELECT @sql += N'DROP PROCEDURE [{schema}].' + QUOTENAME(name) + N';' FROM sys.procedures WHERE SCHEMA_NAME(schema_id) = N'{schema}';
        SELECT @sql += N'DROP FUNCTION [{schema}].' + QUOTENAME(name) + N';' FROM sys.objects WHERE type IN ('FN', 'IF', 'TF') AND SCHEMA_NAME(schema_id) = N'{schema}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;
        SET @sql = N'';
        SELECT @sql += N'ALTER TABLE [{schema}].' + QUOTENAME(t.name) + N' DROP CONSTRAINT ' + QUOTENAME(fk.name) + N';'
        FROM sys.foreign_keys fk JOIN sys.tables t ON t.object_id = fk.parent_object_id WHERE SCHEMA_NAME(t.schema_id) = N'{schema}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;
        SET @sql = N'';
        SELECT @sql += N'DROP VIEW [{schema}].' + QUOTENAME(name) + N';' FROM sys.views WHERE SCHEMA_NAME(schema_id) = N'{schema}';
        SELECT @sql += N'DROP TABLE [{schema}].' + QUOTENAME(name) + N';' FROM sys.tables WHERE SCHEMA_NAME(schema_id) = N'{schema}';
        SELECT @sql += N'DROP SEQUENCE [{schema}].' + QUOTENAME(name) + N';' FROM sys.sequences WHERE SCHEMA_NAME(schema_id) = N'{schema}';
        SELECT @sql += N'DROP TYPE [{schema}].' + QUOTENAME(name) + N';' FROM sys.types WHERE is_user_defined = 1 AND SCHEMA_NAME(schema_id) = N'{schema}';
        IF LEN(@sql) > 0 EXEC sp_executesql @sql;
        IF SCHEMA_ID(N'{schema}') IS NOT NULL EXEC (N'DROP SCHEMA [{schema}]');
        """;

    /// <summary>
    /// The connection the controller's enqueue calls use: a pool of its own, sized to the calls in flight, so a call
    /// never waits for a connection and the observer's reads never queue behind the calls.
    /// </summary>
    public string EnqueueConnectionString(int calls) =>
        Dialect switch
        {
            "pg" => new NpgsqlConnectionStringBuilder(ConnectionString)
            {
                MaxPoolSize = EnqueuePoolSize(calls),
                ApplicationName = "acta-verify-enqueue",
            }.ToString(),
            "mssql" => new SqlConnectionStringBuilder(ConnectionString)
            {
                MaxPoolSize = EnqueuePoolSize(calls),
                ApplicationName = "acta-verify-enqueue",
            }.ToString(),
            _ => ConnectionString,
        };

    /// <summary>The enqueue pool for <paramref name="calls"/> calls in flight, with room for the host's own reads.</summary>
    internal static int EnqueuePoolSize(int calls) => calls + 16;

    /// <summary>
    /// Flushes the server's dirty pages before a measured window, so the window never pays for the writes of the trial
    /// or the seeding before it. SQLite starts from a fresh file, CockroachDB has no CHECKPOINT statement, and
    /// YugabyteDB ignores CHECKPOINT as a no-op. An external server may keep the statement from the login it was
    /// given; the window then starts unflushed. Returns whether one ran.
    /// </summary>
    public async Task<bool> CheckpointAsync(CancellationToken ct)
    {
        if (Provider is not ("pg" or "mssql"))
        {
            return false;
        }
        await using var c = await OpenAsync(ct);
        await using var command = c.CreateCommand();
        command.CommandText = "CHECKPOINT;";
        command.CommandTimeout = 300;
        try
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (UsesExternalServer && ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return false;
        }
        return true;
    }

    public Task<DbConnection> OpenAsync(CancellationToken ct, bool pooling = true) => OpenDirectAsync(ConnectionString, ct, pooling);

    /// <summary>
    /// A PostgreSQL session whose transaction keeps one snapshot until the connection is disposed, as a long report
    /// does. The query is what takes the snapshot: a transaction that has read nothing holds none.
    /// </summary>
    public async Task<DbConnection> HoldSnapshotAsync(CancellationToken ct)
    {
        var connection = await OpenAsync(ct, pooling: false);
        try
        {
            await ExecuteAsync(
                connection,
                "SET idle_in_transaction_session_timeout = 0; BEGIN ISOLATION LEVEL REPEATABLE READ; SELECT count(*) FROM pg_catalog.pg_class;",
                ct
            );
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Throws when the server ended the session <see cref="HoldSnapshotAsync"/> opened, which held nothing from then on.</summary>
    public static Task ProveSnapshotHeldAsync(DbConnection snapshot, CancellationToken ct) => ExecuteAsync(snapshot, "SELECT 1;", ct);

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteScalarAsync(ct);
    }

    /// <summary>Opens a connection to <paramref name="targetConnectionString"/> using this provider's storage dialect.</summary>
    public async Task<DbConnection> OpenDirectAsync(string targetConnectionString, CancellationToken ct, bool pooling = true)
    {
        var connectionString = pooling
            ? targetConnectionString
            : Dialect switch
            {
                "pg" => new NpgsqlConnectionStringBuilder(targetConnectionString) { Pooling = false }.ToString(),
                "mssql" => new SqlConnectionStringBuilder(targetConnectionString) { Pooling = false }.ToString(),
                _ => new SqliteConnectionStringBuilder(targetConnectionString) { Pooling = false }.ToString(),
            };
        DbConnection connection = Dialect switch
        {
            "sqlite" => new SqliteConnection(connectionString),
            "pg" => new NpgsqlConnection(connectionString),
            _ => new SqlConnection(connectionString),
        };
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task RestartDatabaseAsync(CancellationToken ct)
    {
        if (IsCluster)
        {
            throw new InvalidOperationException("Use StopClusterMemberAsync/StartClusterMemberAsync on multi-node clusters.");
        }
        await VerifyOwnershipAsync(ContainerId, ct);
        await DockerAsync(["kill", ContainerId!], null, ct);
        await DockerAsync(["start", ContainerId!], null, ct);
        await WaitUntilAcceptingAsync(ct);
        // The crash cut every pooled connection, and the cases after it in this process share the server.
        NpgsqlConnection.ClearAllPools();
        SqlConnection.ClearAllPools();
    }

    /// <summary>Abruptly kills one owned cluster member container while leaving the surviving members running.</summary>
    public async Task StopClusterMemberAsync(int index, CancellationToken ct)
    {
        if (!IsCluster || index < 0 || index >= _clusterContainers.Count)
        {
            throw new InvalidOperationException("No owned cluster member at the requested index.");
        }
        var id = _clusterContainers[index];
        await VerifyOwnershipAsync(id, ct);
        await DockerAsync(["kill", id], null, ct);
    }

    /// <summary>Starts a previously stopped owned cluster member container and waits until it accepts SQL again.</summary>
    public async Task StartClusterMemberAsync(int index, CancellationToken ct)
    {
        if (!IsCluster || index < 0 || index >= _clusterContainers.Count)
        {
            throw new InvalidOperationException("No owned cluster member at the requested index.");
        }
        var id = _clusterContainers[index];
        await VerifyOwnershipAsync(id, ct);
        await DockerAsync(["start", id], null, ct);
        await WaitUntilDirectAcceptingAsync(_nodeConnectionStrings[index], $"{Provider} n{index + 1}", ct);
        if (Protocol.IsYugabyte(Provider))
        {
            await WaitForYugabyteServersAsync(_nodeConnectionStrings[0], _clusterContainers.Count, ct);
        }
        NpgsqlConnection.ClearAllPools();
    }

    private async Task VerifyOwnershipAsync(string? containerId, CancellationToken ct)
    {
        if (containerId is null || !_ownsContainer)
        {
            throw new InvalidOperationException("This provider has no owned database process.");
        }
        var label = await DockerAsync(["inspect", "--format", "{{index .Config.Labels \"acta.verify.owner\"}}", containerId], null, ct);
        if (label.Trim() != Ownership)
        {
            throw new InvalidOperationException("Database ownership marker mismatch.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsDatabase && !_ownsContainer && !RetainState)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await DropOwnedDatabaseAsync(cleanup.Token);
        }
        if (_ownsContainer)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            List<Exception> errors = [];
            var containers = new HashSet<string>(OwnedContainerIds, StringComparer.Ordinal);
            try
            {
                var discovered = await DockerAsync(
                    ["ps", "-aq", "--no-trunc", "--filter", $"label=acta.verify.owner={Ownership}"],
                    null,
                    timeout.Token
                );
                foreach (var id in discovered.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    containers.Add(id.Trim());
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
            foreach (var id in containers)
            {
                try
                {
                    await VerifyOwnershipAsync(id, timeout.Token);
                    // Successful trials release their anonymous owned volumes; failures retain forensic state.
                    await DockerAsync(RetainState ? ["stop", "--time", "5", id] : ["rm", "-f", "-v", id], null, timeout.Token);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
            if (!RetainState || containers.Count == 0)
            {
                var networks = new HashSet<string>(StringComparer.Ordinal);
                if (_networkId is not null)
                {
                    networks.Add(_networkId);
                }
                if (IsCluster)
                {
                    try
                    {
                        var discovered = await DockerAsync(
                            ["network", "ls", "-q", "--no-trunc", "--filter", $"label=acta.verify.owner={Ownership}"],
                            null,
                            timeout.Token
                        );
                        foreach (var id in discovered.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            networks.Add(id.Trim());
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                }
                foreach (var networkId in networks)
                {
                    try
                    {
                        await DockerAsync(["network", "rm", networkId], null, timeout.Token);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                }
            }
            if (errors.Count > 0)
            {
                throw new AggregateException("One or more owned Docker resources failed to dispose.", errors);
            }
        }
    }

    /// <summary>The label an owned container carries, then the one runs carried before the rename, which cleanup still finds.</summary>
    internal static readonly string[] OwnerLabels = ["acta.verify.owner", "acta.bench.owner"];

    /// <summary>
    /// Lists with sizes the containers labelled acta.verify.owner and the marked b_ databases on the acta-dev servers,
    /// or on the server <see cref="ExternalServer"/> names in their place. With remove it deletes them, unless another
    /// Acta Verify process is running. A machine with no Docker engine lists the external server's databases alone.
    /// </summary>
    public static async Task<int> CleanupAsync(bool remove, CancellationToken ct)
    {
        var failed = false;
        // Only a removal asks who else is running: a listing changes nothing.
        Dictionary<int, string> running = remove
            ? CleanStart.Running(["acta-verify", "Acta.Verify", "acta-bench", "Acta.Bench"], await CleanStart.CommandLinesAsync(ct))
            : [];
        if (running.Count > 0)
        {
            // An ownership marker cannot tell an active run's resources from an abandoned run's.
            Console.WriteLine($"Another Acta Verify process is running (PID {string.Join(", ", running.Keys)}); nothing is removed.");
            (remove, failed) = (false, true);
        }
        var docker = await DockerAnswersAsync(ct);
        if (!docker)
        {
            Console.WriteLine("No Docker engine answers; containers and acta-dev servers are not listed.");
        }
        foreach (var label in docker ? OwnerLabels : [])
        {
            var containers = await DockerAsync(
                ["ps", "-a", "--size", "--filter", "label=" + label, "--format", "{{.ID}}\t{{.Image}}\t{{.Status}}\t{{.Size}}"],
                null,
                ct
            );
            Console.WriteLine($"Containers labelled {label} (writable layer size):");
            foreach (var line in containers.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                Console.WriteLine("  " + line);
                var id = line.Split('\t')[0];
                if (remove)
                {
                    failed |= !await RemoveAsync(id, DockerAsync(["rm", "-f", "-v", id], null, ct));
                }
            }
            var networks = await DockerAsync(["network", "ls", "--filter", "label=" + label, "--format", "{{.ID}}\t{{.Name}}"], null, ct);
            if (!string.IsNullOrWhiteSpace(networks))
            {
                Console.WriteLine($"Networks labelled {label}:");
                foreach (var line in networks.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    Console.WriteLine("  " + line);
                    var id = line.Split('\t')[0];
                    if (remove)
                    {
                        failed |= !await RemoveAsync(id, DockerAsync(["network", "rm", id], null, ct));
                    }
                }
            }
        }
        foreach (var provider in new[] { "pg", "mssql" })
        {
            failed |= !await CleanupDatabasesAsync(provider, remove, docker, ct);
        }
        if (!remove)
        {
            Console.WriteLine("Nothing was removed; acta-verify cleanup --yes removes what is listed.");
        }
        return failed ? 3 : 0;
    }

    private static async Task<bool> DockerAnswersAsync(CancellationToken ct)
    {
        try
        {
            await DockerAsync(["version", "--format", "{{.Server.Version}}"], null, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> CleanupDatabasesAsync(string provider, bool remove, bool docker, CancellationToken ct)
    {
        if (provider == "mssql" && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            Console.WriteLine("SQL Server databases need the managed build (-p:PublishAot=false); not listed.");
            return true;
        }
        string where;
        string administration;
        if (ExternalServer(provider) is { } external)
        {
            (where, administration) = ($"the external {provider} server", external);
        }
        else if (docker && await FindDevServerAsync(provider, ct) is { } server)
        {
            (where, administration) = ($"acta-dev {provider}", server.ConnectionString);
        }
        else
        {
            Console.WriteLine($"No single running acta-dev {provider} server; its databases are not listed.");
            return true;
        }
        await using DbConnection admin = provider == "pg" ? new NpgsqlConnection(administration) : new SqlConnection(administration);
        await admin.OpenAsync(ct);
        List<(string Name, string? Comment, long Bytes)> databases = [];
        await using (var list = admin.CreateCommand())
        {
            list.CommandText =
                provider == "pg"
                    ? "SELECT datname, shobj_description(oid, 'pg_database'), pg_database_size(oid) FROM pg_database WHERE datname LIKE 'b%';"
                    : "SELECT d.name, NULL, SUM(CAST(f.size AS bigint)) * 8192 FROM sys.databases d JOIN sys.master_files f ON f.database_id = d.database_id WHERE d.name LIKE 'b%' AND d.state_desc = 'ONLINE' GROUP BY d.name;";
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                databases.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2)));
            }
        }
        var succeeded = true;
        Console.WriteLine($"Databases on {where} carrying the acta.verify.owner marker:");
        foreach (
            var (name, comment, bytes) in databases.Where(d => d.Name.StartsWith("b_", StringComparison.Ordinal) && Hex32(d.Name[2..]))
        )
        {
            var marker =
                comment?.StartsWith("acta.verify.owner=", StringComparison.Ordinal) == true ? comment["acta.verify.owner=".Length..] : null;
            if (provider == "mssql")
            {
                await using var read = admin.CreateCommand();
                read.CommandText =
                    $"SELECT CAST(value AS nvarchar(100)) FROM [{name}].sys.extended_properties WHERE class=0 AND name=N'acta.verify.owner';";
                marker = await read.ExecuteScalarAsync(ct) as string;
            }
            if (marker is null || !Hex32(marker))
            {
                continue;
            }
            Console.WriteLine($"  {name}  {bytes / 1048576.0:F1} MB");
            if (remove)
            {
                await using var drop = admin.CreateCommand();
                drop.CommandText =
                    provider == "pg"
                        ? $"DROP DATABASE \"{name}\" WITH (FORCE);"
                        : $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];";
                succeeded &= await RemoveAsync(name, drop.ExecuteNonQueryAsync(ct));
            }
        }
        return succeeded;

        static bool Hex32(string text) => text.Length == 32 && text.All(char.IsAsciiHexDigitLower);
    }

    private static async Task<bool> RemoveAsync(string resource, Task removal)
    {
        try
        {
            await removal;
            Console.WriteLine($"  removed {resource}");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"  could not remove {resource} ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    internal static Task<string> DockerAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string>? environment,
        CancellationToken ct
    ) => RunAsync("docker", arguments, environment, ct);

    /// <summary>Runs a tool to its end and returns its output; a cancelled run is killed, and a failing one throws.</summary>
    internal static async Task<string> RunAsync(
        string file,
        IEnumerable<string> arguments,
        Dictionary<string, string>? environment,
        CancellationToken ct
    )
    {
        using var process = new Process();
        process.StartInfo = new(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                process.StartInfo.Environment[name] = value;
            }
        }
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            throw;
        }
        if (process.ExitCode != 0)
        {
            // Docker stderr may include configuration. Keep the public error credential-free.
            await error;
            throw new InvalidOperationException($"{file} {process.StartInfo.ArgumentList[0]} failed (exit {process.ExitCode}).");
        }
        await error;
        return await output;
    }
}
