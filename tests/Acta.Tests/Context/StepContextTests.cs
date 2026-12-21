using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The step key is a published form that providers hold effects under, so these values are pinned byte for byte and
/// never change: SHA-256 over the UTF-8 of <c>{job uuid}/{step name}</c>, then <c>/{discriminator}</c>, its first 16
/// bytes stamped as a version 8 UUID and written dashed and lowercase. The developer guide, "The key's derivation",
/// states the form in full. Each expected key was computed outside Acta with sha256sum.
/// </summary>
public sealed class StepContextTests
{
    private static readonly JobRef Job = new(Guid.Parse("0192f3c4-5b6a-7d8e-9f01-23456789abcd"));

    private static readonly string LongestName = new('n', 128);

    [Theory]
    [InlineData("charge-card", "300858f8-00b5-8369-9a86-1fc50d20791d")]
    [InlineData("billing.charge-card_2", "eaa6047a-fccd-8e57-bb8c-f28ee08d6c14")]
    public void A_key_is_the_stamped_hash_of_the_job_and_the_name(string name, string key) =>
        Assert.Equal(key, new StepContext(name, Job).IdempotencyKey);

    [Fact]
    public void A_key_of_the_longest_name() =>
        Assert.Equal("2098c6fa-9374-8133-946f-28f4ff66884c", new StepContext(LongestName, Job).IdempotencyKey);

    // A ledger's name addresses a job and is no part of its identity, so it is no part of the key.
    [Fact]
    public void A_ref_addressed_to_a_ledger_gives_the_key_of_the_bare_ref() =>
        Assert.Equal("300858f8-00b5-8369-9a86-1fc50d20791d", new StepContext("charge-card", new JobRef(Job.Value, "eu")).IdempotencyKey);

    // A discriminator is hashed as its UTF-8 with its case, its inner spaces, its composition and a byte order mark at
    // its start as they are.
    [Theory]
    [InlineData("refund", "5aca0992-8e50-8700-9eb6-5b937fa5624b")]
    [InlineData("\ufeffrefund", "4c5d6094-b5b3-8ffd-8ba5-c46d38ffe21d")]
    [InlineData("Refund", "f21df7cd-8535-8584-aa08-b7aa42ce500b")]
    [InlineData("two words", "d72b2495-1fe4-8ae1-b47e-5bbf34c287c1")]
    [InlineData("ORDER#42", "822f7e3a-27fe-8d67-b5f9-935c50712dce")]
    [InlineData("\u6ce8\u6587-42", "bba3b245-dd7f-8c9e-83a2-6b18b2aa3348")]
    [InlineData("caf\u00e9", "e0dc989e-3fab-860a-b7b4-85fa5a30a9f2")]
    [InlineData("cafe\u0301", "bdb3e4fe-9976-85ad-9693-ff1d57d9e5aa")]
    [InlineData("\ud83d\ude00", "79e62333-164b-8590-b118-e6761b4c514b")]
    public void A_discriminated_key_hashes_the_discriminator_after_the_name(string discriminator, string key) =>
        Assert.Equal(key, new StepContext("charge-card", Job).IdempotencyKeyFor(discriminator));

    // The white space string.Trim() removes is part of the published form, so a runtime that changed the set would change
    // keys: every character of it is trimmed, and U+180E, a zero-width space and a byte order mark are kept.
    [Fact]
    public void A_discriminator_is_trimmed_of_the_published_white_space_and_no_more()
    {
        const string refund = "5aca0992-8e50-8700-9eb6-5b937fa5624b";
        const string whiteSpace =
            "\u0009\u000a\u000b\u000c\u000d\u0020\u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000";
        var step = new StepContext("charge-card", Job);

        Assert.All(whiteSpace, c => Assert.Equal(refund, step.IdempotencyKeyFor($"{c}refund{c}")));
        Assert.All("\u180e\u200b\ufeff", c => Assert.NotEqual(refund, step.IdempotencyKeyFor($"{c}refund")));
    }

    // The longest text the key hashes, 546 bytes: a 128-character name and 128 code units of three UTF-8 bytes each.
    [Fact]
    public void A_key_of_the_longest_name_and_the_widest_discriminator() =>
        Assert.Equal(
            "283aa5bd-949a-8582-85ef-50a513a6b8e2",
            new StepContext(LongestName, Job).IdempotencyKeyFor(new string('\u6ce8', 128))
        );

    // The hash bytes behind "300858f8-..." hold 0x93 at octet 6 and 0x5a at octet 8, so both stamps change them.
    [Fact]
    public void A_key_is_a_version_8_uuid_of_the_rfc_variant()
    {
        var key = new StepContext("charge-card", Job).IdempotencyKey;
        var uuid = Guid.ParseExact(key, "D");

        Assert.Equal(36, key.Length);
        Assert.Equal(key.ToLowerInvariant(), key);
        Assert.Equal(8, uuid.Version);
        Assert.Equal('8', key[14]);
        Assert.Contains(key[19], "89ab");
        Assert.Equal(0b10, uuid.Variant >> 2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("line/1")]
    [InlineData("nul\0inside")]
    [InlineData("tab\tinside")]
    [InlineData("next\u0085line")]
    public void A_discriminator_that_is_not_a_key_without_a_slash_is_refused(string discriminator) =>
        Assert.Throws<ArgumentException>(() => new StepContext("charge-card", Job).IdempotencyKeyFor(discriminator));

    // The limit counts UTF-16 code units after the trim, so a character outside the basic plane counts as two.
    [Fact]
    public void A_discriminator_past_128_code_units_is_refused()
    {
        var step = new StepContext("charge-card", Job);

        Assert.Equal(36, step.IdempotencyKeyFor(new string('x', 128)).Length);
        Assert.Equal(36, step.IdempotencyKeyFor($" {new string('x', 128)} ").Length);
        Assert.Throws<ArgumentException>(() => step.IdempotencyKeyFor(new string('x', 129)));
        Assert.Equal(36, step.IdempotencyKeyFor(string.Concat(Enumerable.Repeat("\ud83d\ude00", 64))).Length);
        Assert.Throws<ArgumentException>(() => step.IdempotencyKeyFor(string.Concat(Enumerable.Repeat("\ud83d\ude00", 65))));
    }

    // With no slash in a name or a discriminator, the text of a plain key is never the text of a discriminated one.
    [Fact]
    public async Task A_step_run_under_a_slashed_name_fails_before_its_body()
    {
        var ctx = new RecordingJobContext();

        await Assert.ThrowsAsync<InvalidDurableNameException>(() =>
            ctx.RunStepAsync("charge/card", _ => throw new InvalidOperationException("must not run"))
        );
    }

    // The name is hashed as it is stored. The double's job ref is the empty uuid, so the text is
    // "00000000000000000000000000000000/charge".
    [Fact]
    public async Task A_step_run_under_a_padded_mixed_case_name_is_handed_the_key_of_its_stored_name()
    {
        var ctx = new RecordingJobContext();
        string? seen = null;

        await ctx.RunStepAsync(" Charge ", step =>
        {
            seen = step.IdempotencyKey;
            return Task.CompletedTask;
        });

        Assert.Equal("d73903cf-2229-8b14-94b1-04b78ef1e781", seen);
    }
}
