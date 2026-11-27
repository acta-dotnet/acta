using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// A lock key's number is part of the lock's identity: every process and every database release must compute the same one,
/// so the numbers are written here, never derived.
/// </summary>
public sealed class AdvisoryLockKeyTests
{
    [Theory]
    // The published FNV-1a vectors, read as signed: 0x811C9DC5, 0xE40C292C, 0xBF9CF968.
    [InlineData("", -2128831035)]
    [InlineData("a", -468965076)]
    [InlineData("foobar", -1080231576)]
    [InlineData("é", 513665217)]
    // The keys of the default schema.
    [InlineData("acta.schedules", 1003051466)]
    [InlineData("acta.calendars", 258457967)]
    [InlineData("acta-migrations", 2029727588)]
    [InlineData("acta-ledger", -770271880)]
    [InlineData("acta-outbox", 548105028)]
    public void A_key_numbers_as_fixed(string key, int number) => Assert.Equal(number, AdvisoryLockKey.Of(key));

    [Fact]
    public void A_statement_takes_its_schema_keys_as_int4()
    {
        var rendered = SchemaQualifier.Render(
            "SELECT pg_advisory_xact_lock({{schedules_lock_key}}, 1), pg_advisory_xact_lock({{calendars_lock_key}}, 2);",
            "pg",
            "acta"
        );

        Assert.Equal(
            "SELECT pg_advisory_xact_lock(CAST(1003051466 AS INT4), 1), pg_advisory_xact_lock(CAST(258457967 AS INT4), 2);",
            rendered
        );
    }
}
