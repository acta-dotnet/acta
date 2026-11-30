using Xunit.Sdk;
using Xunit.v3;

namespace Acta.Tests.Conformance.Testing;

/// <summary>Places the deadlock census last among the non-parallel collections so every spec, DDL included, is counted.</summary>
public sealed class DeadlockCensusLastOrderer : ITestCollectionOrderer
{
    public const string DeadlockCensusCollectionName = "deadlock-census";

    public IReadOnlyCollection<TTestCollection> OrderTestCollections<TTestCollection>(IReadOnlyCollection<TTestCollection> testCollections)
        where TTestCollection : ITestCollection =>
        testCollections
            .OrderBy(c => string.Equals(c.TestCollectionDisplayName, DeadlockCensusCollectionName, StringComparison.Ordinal) ? 1 : 0)
            .ToList();
}
