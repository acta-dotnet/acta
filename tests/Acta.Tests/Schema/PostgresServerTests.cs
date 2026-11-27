using Acta.Postgres;
using Xunit;

namespace Acta.Tests.Schema;

/// <summary>
/// <see cref="PostgresSchemaMigrator.ServerOf"/> names the server from the <c>version()</c> each one answers, as
/// PostgreSQL 18.6, YugabyteDB 2026.1.3.1 and CockroachDB 26.4.1 answered it.
/// </summary>
public class PostgresServerTests
{
    [Fact]
    public void PostgreSQL_is_read_from_its_version() =>
        Assert.Equal(
            PostgresServer.PostgreSql,
            PostgresSchemaMigrator.ServerOf(
                "PostgreSQL 18.6 (Debian 18.6-1.pgdg13+2) on x86_64-pc-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit"
            )
        );

    [Fact]
    public void YugabyteDB_is_read_from_its_version() =>
        Assert.Equal(
            PostgresServer.YugabyteDb,
            PostgresSchemaMigrator.ServerOf(
                "PostgreSQL 15.12-YB-2026.1.3.1-b0 on x86_64-pc-linux-gnu, compiled by clang version 21.1.1 "
                    + "(https://github.com/yugabyte/llvm-project.git efca861cc42178cc4c555d605b36c79d7d121cc1), 64-bit"
            )
        );

    [Fact]
    public void CockroachDB_is_read_from_its_version() =>
        Assert.Equal(
            PostgresServer.CockroachDb,
            PostgresSchemaMigrator.ServerOf("CockroachDB CCL v26.4.1 (x86_64-pc-linux-gnu, built 2026/11/12 19:17:49, go1.26.10)")
        );
}
