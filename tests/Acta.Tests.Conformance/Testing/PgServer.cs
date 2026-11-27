namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// A server that speaks PostgreSQL's protocol, as <see cref="IntegrationConfig.PostgresServer"/> names the one behind
/// <c>ACTA_TEST_PG</c>.
/// </summary>
internal enum PgServer
{
    PostgreSql,
    CockroachDb,
    YugabyteDb,
}
