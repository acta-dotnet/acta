using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Unit tests for <c>SqlStatementSplitter</c>, which splits multi-statement PostgreSQL inline batches for
/// statement-by-statement execution on YugabyteDB.
/// </summary>
public class SqlStatementSplitterTests
{
    [Fact]
    public void Splits_top_level_semicolons_while_ignoring_comments_strings_and_dollar_quotes()
    {
        const string sql = """
            -- leading; comment
            SELECT 'a;b', 'it''s;ok', E'esc\';still', "col;name", foo$bar$baz, $1
            /* outer ; /* nested ; */ still comment */
            FROM t;
            SELECT $$dollar;quoted$$, $tag$tagged;quote$tag$;
            -- trailing comment only
            """;

        var statements = SqlStatementSplitter.Split(sql);

        Assert.Equal(2, statements.Count);
        Assert.Contains("foo$bar$baz", statements[0], StringComparison.Ordinal);
        Assert.Contains("FROM t", statements[0], StringComparison.Ordinal);
        Assert.Equal("SELECT $$dollar;quoted$$, $tag$tagged;quote$tag$", statements[1]);
    }

    [Fact]
    public void Splits_every_embedded_inline_postgres_sql_resource_into_non_empty_statements()
    {
        var assembly = typeof(DbSession).Assembly;
        var resources = assembly
            .GetManifestResourceNames()
            .Where(name => name.EndsWith(".pg.sql", StringComparison.Ordinal) && !name.Contains(".routine.", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(resources);

        foreach (var name in resources)
        {
            using var stream = assembly.GetManifestResourceStream(name);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream!);
            var statements = SqlStatementSplitter.Split(reader.ReadToEnd());
            Assert.NotEmpty(statements);
            Assert.All(statements, s => Assert.False(string.IsNullOrWhiteSpace(s)));
        }

        // Known multi-statement and single-statement operations split as expected.
        var catalog = new SqlResourceCatalog("pg", "acta");
        Assert.Equal(6, SqlStatementSplitter.Split(catalog.Load("CancelDefinitionJobs")).Count);
        Assert.Equal(2, SqlStatementSplitter.Split(catalog.Load("ClaimOutbox")).Count);
        Assert.Single(SqlStatementSplitter.Split(catalog.Load("MarkDeadWorkers")));
    }
}
