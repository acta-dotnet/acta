using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Xunit;

[assembly: AssemblyFixture(typeof(SchemasUpFront))]

namespace Acta.Tests.Conformance.Schema;

/// <summary>
/// The shared schema and every spec class's own, installed before the first test. Installed at a class's first fact
/// instead, a schema waits its turn in <see cref="TestDdl"/> under the run's load, and on CockroachDB its CREATE SCHEMA
/// aborts the transactions running beside it with "descriptor modified".
/// </summary>
public sealed class SchemasUpFront : IAsyncLifetime
{
    public ValueTask InitializeAsync() => ActaTestBase<ConformanceFixture>.EnsureSchemasAsync(typeof(SchemasUpFront).Assembly);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
