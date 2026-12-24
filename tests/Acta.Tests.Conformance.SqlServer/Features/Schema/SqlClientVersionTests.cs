using System.Reflection;
using Acta.SqlServer;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Schema;

/// <summary>
/// The suite certifies a driver major by running on it, so a run that loaded another version than the one it stands for
/// fails.
/// </summary>
public sealed class SqlClientVersionTests
{
    [Fact]
    public void The_run_loaded_the_driver_it_was_meant_to() =>
        Assert.Equal(PackagePins.Meant(PackagePins.SqlClient), PackagePins.Loaded(PackagePins.SqlClient));

    [Fact]
    public void The_loaded_driver_is_of_a_certified_major() =>
        Assert.Contains(Assembly.Load(PackagePins.SqlClient).GetName().Version!.Major, SqlServerSchemaMigrator.CertifiedDriverMajors);
}
