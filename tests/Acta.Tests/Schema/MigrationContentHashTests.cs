using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Acta.Tests.Schema;

/// <summary>
/// The content hash the runner records for a migration it applies: SHA-256 over the file as shipped, so a Windows
/// checkout with CRLF endings and a Linux one with LF record the same value.
/// </summary>
public sealed class MigrationContentHashTests
{
    private const string Lf =
        "CREATE TABLE {{schema}}.widgets (id INT);\nINSERT INTO {{schema}}.migrations (name, content_hash)\n"
        + "VALUES ('M20260101000000_init', {{content_hash}});\n";

    [Fact]
    public void A_crlf_copy_and_an_lf_copy_of_a_file_hash_alike()
    {
        var crlf = Lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.Equal(
            new SchemaMigration("M20260101000000_init", Lf).ContentHash,
            new SchemaMigration("M20260101000000_init", crlf).ContentHash
        );
    }

    [Fact]
    public void The_hash_is_the_lowercase_hex_sha256_of_the_lf_bytes_with_the_tokens_unfilled()
    {
        var hash = new SchemaMigration("M20260101000000_init", Lf).ContentHash;

        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Lf))), hash);
    }
}
