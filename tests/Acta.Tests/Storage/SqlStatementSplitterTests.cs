using Acta.Tests.Conformance.Sql;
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
    public void Splits_every_inline_postgres_sql_file_into_non_empty_statements()
    {
        var files = ProviderSqlResources
            .Enumerate("pg")
            .Where(file => !file.LogicalPath.Contains(".routine.", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);

        foreach (var (_, sql) in files)
        {
            var statements = SqlStatementSplitter.Split(sql);
            Assert.NotEmpty(statements);
            Assert.All(statements, s => Assert.False(string.IsNullOrWhiteSpace(s)));
        }

        // Known multi-statement and single-statement operations split as expected.
        var catalog = ProviderSqlResources.Catalog("pg", "acta");
        Assert.Equal(6, SqlStatementSplitter.Split(catalog.Load("CancelDefinitionJobs")).Count);
        Assert.Equal(2, SqlStatementSplitter.Split(catalog.Load("ClaimOutbox")).Count);
        Assert.Single(SqlStatementSplitter.Split(catalog.Load("MarkDeadWorkers")));
    }

    // What the text holds at each place a semicolon does not end a statement, and at the end of the input, where the
    // scanner has no next character to look at.
    public static TheoryData<string, string[]> Batches =>
        new()
        {
            { "", [] },
            { " \n\t ", [] },
            { "SELECT 1; SELECT 2", ["SELECT 1", "SELECT 2"] },
            { ";;SELECT 1;;", ["SELECT 1"] },
            // A minus is an operator; two start a comment, which runs to the end of its line.
            { "SELECT 1 - 2; SELECT 3", ["SELECT 1 - 2", "SELECT 3"] },
            { "SELECT 1 -- a; b\n; SELECT 2", ["SELECT 1 -- a; b", "SELECT 2"] },
            { "SELECT 1; -- a comment alone", ["SELECT 1"] },
            { "SELECT 1 -", ["SELECT 1 -"] },
            // A block comment nests, and one never closed runs to the end.
            { "SELECT 1 /* a; /* b; */ c; */; SELECT 2", ["SELECT 1 /* a; /* b; */ c; */", "SELECT 2"] },
            { "SELECT 1 / 2; SELECT 3", ["SELECT 1 / 2", "SELECT 3"] },
            { "SELECT 1 /", ["SELECT 1 /"] },
            { "/* open; never closed", [] },
            { "/* a /", [] },
            { "/* a *", [] },
            { "SELECT 1 /* c */", ["SELECT 1 /* c */"] },
            // A quote is doubled inside a literal; a backslash escapes one only in an E'' literal.
            { "SELECT 'a;b'; SELECT 2", ["SELECT 'a;b'", "SELECT 2"] },
            { "SELECT 'it''s;'; SELECT 2", ["SELECT 'it''s;'", "SELECT 2"] },
            { @"SELECT E'a\';b'; SELECT 2", [@"SELECT E'a\';b'", "SELECT 2"] },
            { @"E'a\';b'", [@"E'a\';b'"] },
            { @"SELECT 'a\'; SELECT 2", [@"SELECT 'a\'", "SELECT 2"] },
            // An E that ends an identifier is no prefix.
            { @"SELECT nameE'a\'; SELECT 2", [@"SELECT nameE'a\'", "SELECT 2"] },
            { "SELECT 'a'", ["SELECT 'a'"] },
            { "'a;b'; SELECT 2", ["'a;b'", "SELECT 2"] },
            { @"SELECT ('a\'); SELECT 2", [@"SELECT ('a\')", "SELECT 2"] },
            { "SELECT 'never closed; b", ["SELECT 'never closed; b"] },
            { @"SELECT E'a\", [@"SELECT E'a\"] },
            { "SELECT \"a;b\", \"c\"\"d;\"; SELECT 2", ["SELECT \"a;b\", \"c\"\"d;\"", "SELECT 2"] },
            { "SELECT \"a\"", ["SELECT \"a\""] },
            { "SELECT \"never closed; b", ["SELECT \"never closed; b"] },
            // A dollar quote closes on its own tag; a parameter and a dollar inside a name open none.
            { "SELECT $$a;b$$; SELECT 2", ["SELECT $$a;b$$", "SELECT 2"] },
            { "SELECT $t1$a;$$;b$t1$; SELECT 2", ["SELECT $t1$a;$$;b$t1$", "SELECT 2"] },
            { "SELECT $1; SELECT $2", ["SELECT $1", "SELECT $2"] },
            { "SELECT a$b$; SELECT 2", ["SELECT a$b$", "SELECT 2"] },
            { "SELECT $$never closed; b", ["SELECT $$never closed; b"] },
            { "SELECT $$$$; SELECT 2", ["SELECT $$$$", "SELECT 2"] },
            { "SELECT 1; SELECT $", ["SELECT 1", "SELECT $"] },
            { "SELECT 1; SELECT $a", ["SELECT 1", "SELECT $a"] },
            { "SELECT 1; SELECT $a;", ["SELECT 1", "SELECT $a"] },
        };

    [Theory]
    [MemberData(nameof(Batches))]
    public void A_batch_splits_only_at_semicolons_that_end_a_statement(string sql, string[] expected) =>
        Assert.Equal(expected, SqlStatementSplitter.Split(sql));
}
