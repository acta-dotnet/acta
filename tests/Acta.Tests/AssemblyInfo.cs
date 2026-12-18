// Acta.Tests is the provider-neutral runnable-test assembly. The abstract conformance
// specs that per-provider projects subclass live in Acta.Tests.Conformance; the
// InternalsVisibleTo grants for those projects sit on that library, not here.
using Acta.Tests.Conformance.Testing;
using Xunit;

[assembly: AssemblyFixture(typeof(TempLeftovers))]
