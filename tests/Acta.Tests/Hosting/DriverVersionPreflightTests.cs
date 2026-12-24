using System.Reflection;
using Acta.Postgres;
using Acta.Sqlite;
using Acta.SqlServer;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// The driver-major check at provider bootstrap: the package dependency is an unbounded floor, so the host decides
/// the driver version, and a major Acta was not certified on is reported once and never stops the host. A run is also
/// held to the versions it stands for, of the drivers and of Cronos, so one meant for the floors cannot pass on the
/// versions the repository runs on.
/// </summary>
public sealed class DriverVersionPreflightTests
{
    private static readonly Assembly Sqlite = typeof(Microsoft.Data.Sqlite.SqliteConnection).Assembly;

    private static int LoadedMajor(Assembly assembly) => assembly.GetName().Version!.Major;

    [Fact]
    public void A_certified_major_says_nothing()
    {
        var loaded = LoadedMajor(Sqlite);
        var log = new CapturingLogger();
        DriverVersionPreflight.Run(Sqlite, [loaded - 1, loaded, loaded + 1], log);
        Assert.Empty(log.Entries);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(3)]
    public void An_uncertified_major_logs_one_warning_naming_it_and_the_certified_ones_and_continues(int offset)
    {
        // Both directions: a driver behind the certified major can be missing behavior Acta relies on, and one ahead
        // of it is a new major because its authors reserved the right to change something.
        var loaded = LoadedMajor(Sqlite);
        var log = new CapturingLogger();

        DriverVersionPreflight.Run(Sqlite, [loaded - offset, loaded + 7], log);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("driver-version-preflight", (string)entry.Values["{OriginalFormat}"]!, StringComparison.Ordinal);
        Assert.Contains("driver-major-mismatch", (string)entry.Values["{OriginalFormat}"]!, StringComparison.Ordinal);
        Assert.Contains($"Microsoft.Data.Sqlite major {loaded} is loaded", (string)entry.Values["ActaDetail"]!, StringComparison.Ordinal);
        Assert.EndsWith(
            $"certified against major {loaded - offset}, {loaded + 7}",
            (string)entry.Values["ActaDetail"]!,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_host_without_logging_still_starts() => DriverVersionPreflight.Run(Sqlite, [LoadedMajor(Sqlite) + 3], log: null);

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, IReadOnlyDictionary<string, object?> Values)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) =>
            Entries.Add(
                (
                    logLevel,
                    (state as IEnumerable<KeyValuePair<string, object?>>)?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                        ?? new Dictionary<string, object?>(StringComparer.Ordinal)
                )
            );
    }
}

/// <summary>
/// Each provider hard-codes the driver majors it was certified against, and <c>Directory.Packages.props</c> pins the
/// drivers. A pin moved to a major no suite ran on, and a run that loaded another driver than the one it stands for,
/// both fail here.
/// </summary>
public sealed class DriverMajorParityTests
{
    public static TheoryData<string, int[]> Certified =>
        new()
        {
            { "Microsoft.Data.Sqlite", [SqliteSchemaMigrator.CertifiedDriverMajor] },
            { "Npgsql", [PostgresSchemaMigrator.CertifiedDriverMajor] },
            { PackagePins.SqlClient, SqlServerSchemaMigrator.CertifiedDriverMajors },
        };

    [Theory]
    [MemberData(nameof(Certified))]
    public void The_floor_and_the_version_the_repository_runs_on_are_of_a_certified_major(string package, int[] certified)
    {
        var (version, floor) = PackagePins.Of(package);

        Assert.Contains(Version.Parse(version).Major, certified);
        Assert.Contains(Version.Parse(floor).Major, certified);
    }

    [Theory]
    [InlineData("Microsoft.Data.Sqlite")]
    [InlineData("Npgsql")]
    [InlineData(PackagePins.SqlClient)]
    [InlineData("Cronos")]
    public void The_run_loaded_the_version_it_was_meant_to(string package) =>
        Assert.Equal(PackagePins.Meant(package), PackagePins.Loaded(package));
}
