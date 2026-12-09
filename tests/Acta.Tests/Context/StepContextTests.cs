using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The step key is a protocol providers store, so these values are pinned byte for byte: SHA-256 over the UTF-8 of
/// <c>{job uuid}/{step name}/{started execution number}</c>, then <c>/{discriminator}</c>, its first 16 bytes stamped
/// as a version 8 UUID and written dashed and lowercase. Each expected key was computed outside Acta with sha256sum.
/// </summary>
public sealed class StepContextTests
{
    private static readonly JobRef Job = new(Guid.Parse("0192f3c4-5b6a-7d8e-9f01-23456789abcd"));

    [Theory]
    [InlineData("charge-card", 3, "c3e7dfc6-6e6f-8113-a149-4abd3b774856")]
    [InlineData("charge-card", 4, "72cda682-3ad6-8ec8-abf2-fa7ce072542d")]
    public void A_key_is_the_stamped_hash_of_the_job_the_name_and_the_started_execution(string name, long started, string key) =>
        Assert.Equal(key, new StepContext(name, Job, started).IdempotencyKey);

    [Fact]
    public void A_discriminated_key_hashes_the_discriminator_after_the_step()
    {
        var step = new StepContext("charge-card", Job, 3);

        Assert.Equal("7bf1464e-a63f-86c5-abd9-d35d5f91a81a", step.IdempotencyKeyFor("refund"));
        Assert.Equal(step.IdempotencyKeyFor("refund"), step.IdempotencyKeyFor(" refund "));
        Assert.NotEqual(step.IdempotencyKeyFor("refund"), step.IdempotencyKeyFor("Refund"));
        Assert.NotEqual(step.IdempotencyKey, step.IdempotencyKeyFor("refund"));
    }

    // The hash bytes behind "72cda682-..." hold 0xae at octet 6 and 0x6b at octet 8, so both stamps change them.
    [Fact]
    public void A_key_is_a_version_8_uuid_of_the_rfc_variant()
    {
        var key = new StepContext("charge-card", Job, 4).IdempotencyKey;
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
    public void A_discriminator_that_is_not_a_key_without_a_slash_is_refused(string discriminator) =>
        Assert.Throws<ArgumentException>(() => new StepContext("charge-card", Job, 3).IdempotencyKeyFor(discriminator));

    [Fact]
    public void A_discriminator_past_128_characters_is_refused()
    {
        var step = new StepContext("charge-card", Job, 3);

        Assert.Equal(36, step.IdempotencyKeyFor(new string('x', 128)).Length);
        Assert.Throws<ArgumentException>(() => step.IdempotencyKeyFor(new string('x', 129)));
    }

    [Fact]
    public void A_discriminator_in_any_script_gives_a_key_of_its_own_at_the_longest_name_and_text()
    {
        // The longest text the key hashes: a 128-character name and 128 code units of three UTF-8 bytes each.
        var step = new StepContext(new string('n', 128), Job, long.MaxValue);
        var widest = new string('\u6ce8', 128);

        var key = step.IdempotencyKeyFor(widest);

        Assert.Equal(36, key.Length);
        Assert.Equal(key, step.IdempotencyKeyFor(widest));
        Assert.NotEqual(key, step.IdempotencyKeyFor(new string('\u6ce8', 127) + "\u6587"));
        Assert.NotEqual(step.IdempotencyKeyFor("two words"), step.IdempotencyKeyFor("twowords"));
    }

    [Fact]
    public async Task The_recording_context_hands_its_steps_the_key_of_a_first_start_in_its_execution()
    {
        var ctx = new RecordingJobContext();
        string? seen = null;

        await ctx.RunStepAsync("charge", step =>
        {
            seen = step.IdempotencyKey;
            return Task.CompletedTask;
        });

        // The double's job ref is the empty uuid and its execution is 1: the hash of "000...000/charge/1".
        Assert.Equal("8836b608-6101-8aa5-a56c-46b566a66664", seen);
    }
}
