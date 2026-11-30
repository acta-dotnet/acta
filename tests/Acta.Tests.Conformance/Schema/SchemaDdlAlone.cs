using Xunit;

namespace Acta.Tests.Conformance.Schema;

/// <summary>
/// Specs that create or drop schemas or alter database settings in the shared test database, with parallelization off,
/// so xUnit runs them after every parallel spec finishes. On CockroachDB a CREATE SCHEMA or DROP SCHEMA bumps the
/// database descriptor and aborts concurrent transactions with 40001; on SQL Server ALTER DATABASE waits on active writers.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SchemaDdlAlone
{
    public const string Name = "schema-ddl";
}
