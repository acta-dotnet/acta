using System.Text.Json;
using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// Freezes the public JobRef format: "job_" plus the Guid's 32 lowercase hex digits, its N format. The golden pair
/// below is the format contract; changing either value breaks every externally stored job ref.
/// </summary>
public class JobRefTests
{
    private static readonly Guid GoldenGuid = Guid.Parse("01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d");
    private const string GoldenRef = "job_01a14f4e954e7bf68ac609f3fcad8e3d";

    [Fact]
    public void Formats_golden_guid_stably()
    {
        Assert.Equal(GoldenRef, new JobRef(GoldenGuid).ToString());
    }

    [Fact]
    public void Parses_golden_ref_back_to_guid()
    {
        Assert.True(JobRef.TryParse(GoldenRef, out var jobRef));
        Assert.Equal(GoldenGuid, jobRef.Value);
    }

    [Fact]
    public void Parses_uppercase_hex_and_emits_lowercase()
    {
        Assert.True(JobRef.TryParse("job_01A14F4E954E7BF68AC609F3FCAD8E3D", out var jobRef));
        Assert.Equal(GoldenGuid, jobRef.Value);
        Assert.Equal(GoldenRef, jobRef.ToString());
    }

    [Fact]
    public void Rejects_the_crockford_form()
    {
        Assert.False(JobRef.TryParse("job_2n1t201rmv87aae5j4csam8000", out _));
        Assert.False(JobRef.TryParse("job_01m3f3jf65ettsq0k29zbzjk0h", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("job_")]
    [InlineData("01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d")]
    [InlineData("job_01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d")]
    [InlineData("job_{01a14f4e954e7bf68ac609f3fcad8e3d}")]
    [InlineData("JOB_01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("Job_01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("job_01a14f4e954e7bf68ac609f3fcad8e3")]
    [InlineData("job_01a14f4e954e7bf68ac609f3fcad8e3d0")]
    [InlineData("job_01a14f4e954e7bf68ac609f3fcad8e3g")]
    [InlineData("job_+1a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("job_0xa14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData(" job_01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("job_01a14f4e954e7bf68ac609f3fcad8e3d ")]
    [InlineData("job_ 1a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("job-01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("ref_01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("alr_01a14f4e954e7bf68ac609f3fcad8e3d")]
    public void Rejects_malformed_refs(string? value)
    {
        Assert.False(JobRef.TryParse(value, out _));
    }

    [Fact]
    public void Parse_throws_on_malformed_ref()
    {
        Assert.Throws<FormatException>(() => JobRef.Parse("job_nope"));
    }

    [Fact]
    public void New_creates_unique_round_trippable_refs()
    {
        var a = JobRef.New();
        var b = JobRef.New();
        Assert.NotEqual(a, b);
        Assert.True(JobRef.TryParse(a.ToString(), out var parsed));
        Assert.Equal(a, parsed);
    }

    [Fact]
    public void Round_trips_arbitrary_guids()
    {
        for (var i = 0; i < 100; i++)
        {
            var guid = Guid.NewGuid();
            Assert.Equal(JobRef.Prefix + guid.ToString("N"), new JobRef(guid).ToString());
            Assert.True(JobRef.TryParse(new JobRef(guid).ToString(), out var parsed));
            Assert.Equal(guid, parsed.Value);
        }
    }

    [Fact]
    public void Json_round_trips_as_canonical_string()
    {
        var json = JsonSerializer.Serialize(new JobRef(GoldenGuid));
        Assert.Equal($"\"{GoldenRef}\"", json);
        Assert.Equal(new JobRef(GoldenGuid), JsonSerializer.Deserialize<JobRef>(json));
    }

    [Fact]
    public void Json_rejects_malformed_ref()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobRef>("\"job_nope\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobRef>("\"job_2n1t201rmv87aae5j4csam8000\""));
    }

    /// <summary>An address is the ref, @, and a ledger name as written; it parses to the same Guid and renders back unchanged.</summary>
    [Theory]
    [InlineData("eu")]
    [InlineData("a")]
    [InlineData("abcdefgh")]
    [InlineData("eu1")]
    [InlineData("eu-west-1")]
    [InlineData("prod-eu")]
    [InlineData("abcdefgh-ijklmn1")]
    public void An_address_round_trips(string ledger)
    {
        Assert.True(JobRef.TryParse($"{GoldenRef}@{ledger}", out var jobRef));
        Assert.Equal((GoldenGuid, ledger), (jobRef.Value, jobRef.Ledger));
        Assert.Equal($"{GoldenRef}@{ledger}", jobRef.ToString());
        Assert.Equal($"{GoldenRef}@{ledger}", new JobRef(GoldenGuid, ledger).ToString());
        Assert.Equal($"{GoldenRef}@{ledger}", JobRef.Parse("job_01A14F4E954E7BF68AC609F3FCAD8E3D@" + ledger).ToString());
    }

    /// <summary>
    /// An address may name the ledger by its ref, which outlives a rename. Its hex parses in any casing and renders
    /// lowercase, so two addresses of one ledger are equal.
    /// </summary>
    [Theory]
    [InlineData("ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01")]
    [InlineData("ldg_01A14F4D7B2A7C4F8E1D3B5A6C7E9F01")]
    public void An_address_by_ledger_ref_parses_and_renders_lowercase(string ledger)
    {
        const string Rendered = GoldenRef + "@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01";

        Assert.True(JobRef.TryParse($"{GoldenRef}@{ledger}", out var jobRef));
        Assert.Equal((GoldenGuid, "ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01"), (jobRef.Value, jobRef.Ledger));
        Assert.Equal(Rendered, jobRef.ToString());
        Assert.Equal(jobRef, new JobRef(GoldenGuid, ledger));
        Assert.Equal(GoldenRef, jobRef.Bare.ToString());
    }

    [Theory]
    [InlineData(GoldenRef + "@")]
    [InlineData(GoldenRef + "@ldg_")]
    [InlineData(GoldenRef + "@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f0")]
    [InlineData(GoldenRef + "@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f012")]
    [InlineData(GoldenRef + "@LDG_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01")]
    [InlineData(GoldenRef + "@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01@eu")]
    [InlineData(GoldenRef + "@" + GoldenRef)]
    [InlineData(GoldenRef + "@Eu")]
    [InlineData(GoldenRef + "@EU")]
    [InlineData(GoldenRef + "@1eu")]
    [InlineData(GoldenRef + "@abcdefgh-ijklmn12")]
    [InlineData(GoldenRef + "@eu@us")]
    [InlineData(GoldenRef + "@eu ")]
    [InlineData(GoldenRef + "@-eu")]
    [InlineData(GoldenRef + "@eu-")]
    [InlineData(GoldenRef + "@a_b")]
    [InlineData(GoldenRef + "@e.u")]
    [InlineData(GoldenRef + "@Ku")]
    [InlineData(GoldenRef + "eu")]
    [InlineData(GoldenRef + "#eu")]
    [InlineData("@eu")]
    [InlineData("job_@eu")]
    public void Rejects_malformed_addresses(string value)
    {
        Assert.False(JobRef.TryParse(value, out _));
        Assert.Throws<FormatException>(() => JobRef.Parse(value));
    }

    /// <summary>An address carries no address of its own, however long the chain: the parse answers false and nests no call.</summary>
    [Fact]
    public void A_chain_of_addresses_is_rejected_without_nesting()
    {
        var chain = GoldenRef + string.Concat(Enumerable.Repeat("@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01", 100_000));

        Assert.False(JobRef.TryParse(chain, out _));
        Assert.Throws<ArgumentException>(() => new JobRef(GoldenGuid, chain[(GoldenRef.Length + 1)..]));
    }

    /// <summary>The constructor holds a ledger to the name rule as written, so no ref holds an address that does not parse.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Eu")]
    [InlineData("1eu")]
    [InlineData("abcdefgh-ijklmn12")]
    [InlineData("eu-")]
    [InlineData(" eu")]
    [InlineData("e@u")]
    [InlineData("ldg_nope")]
    [InlineData("ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f0")]
    public void The_constructor_refuses_a_ledger_that_is_not_a_ledger_name(string ledger)
    {
        Assert.Throws<ArgumentException>(() => new JobRef(GoldenGuid, ledger));
    }

    /// <summary>Equality is of addresses: a bare ref is not the addressed one, and equals its bare form.</summary>
    [Fact]
    public void A_bare_ref_equals_an_address_only_through_its_bare_form()
    {
        var bare = new JobRef(GoldenGuid);
        var eu = new JobRef(GoldenGuid, "eu");

        Assert.NotEqual(bare, eu);
        Assert.NotEqual(eu, new JobRef(GoldenGuid, "us"));
        Assert.Equal(eu, JobRef.Parse(GoldenRef + "@eu"));
        Assert.Equal(bare, eu.Bare);
        Assert.Null(eu.Bare.Ledger);
        Assert.Equal(bare, bare.Bare);
        Assert.Equal(GoldenGuid, (Guid)eu);
    }

    [Fact]
    public void An_address_json_round_trips_and_a_malformed_one_is_refused()
    {
        var json = JsonSerializer.Serialize(new JobRef(GoldenGuid, "eu"));

        Assert.Equal($"\"{GoldenRef}@eu\"", json);
        Assert.Equal(new JobRef(GoldenGuid, "eu"), JsonSerializer.Deserialize<JobRef>(json));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobRef>($"\"{GoldenRef}@EU\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobRef>($"\"{GoldenRef}@\""));
    }
}
