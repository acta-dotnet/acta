using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The step key is a protocol providers store, so these values are pinned byte for byte: SHA-256 over the UTF-8 of
/// <c>{job uuid}/{step name}/{reset count}/{started execution number}</c>, then <c>/{discriminator}</c>, its first 16
/// bytes stamped as a version 8 UUID and written dashed and lowercase. An ordinary step has no start and hashes 0 for
/// it. Each expected key was computed outside Acta with sha256sum.
/// </summary>
public sealed class StepContextTests
{
    private static readonly JobRef Job = new(Guid.Parse("0192f3c4-5b6a-7d8e-9f01-23456789abcd"));

    [Theory]
    [InlineData("charge-card", 0, 0, "128813e8-0538-85da-98df-db58be1b5bf5")]
    [InlineData("charge-card", 1, 0, "07739330-a144-8844-888a-609f0e6c657b")]
    [InlineData("charge-card", 0, 3, "52e57308-1bd0-8a65-a154-7060efcb0b5e")]
    [InlineData("charge-card", 2, 3, "846695ce-dd51-850a-a76b-76bffa38d88b")]
    public void A_key_is_the_stamped_hash_of_the_job_the_name_the_reset_count_and_the_started_execution(
        string name,
        long resetCount,
        long started,
        string key
    ) => Assert.Equal(key, new StepContext(name, Job, resetCount, started).IdempotencyKey);

    [Fact]
    public void A_discriminated_key_hashes_the_discriminator_after_the_step()
    {
        var step = new StepContext("charge-card", Job, 0, 0);

        Assert.Equal("ae720fcb-16f7-8a97-b950-21da6651c15c", step.IdempotencyKeyFor("refund"));
        Assert.Equal("de03cf71-27e4-8ac5-9bfa-28c7db0af7a6", new StepContext("charge-card", Job, 0, 3).IdempotencyKeyFor("refund"));
        Assert.Equal(step.IdempotencyKeyFor("refund"), step.IdempotencyKeyFor(" refund "));
        Assert.NotEqual(step.IdempotencyKeyFor("refund"), step.IdempotencyKeyFor("Refund"));
        Assert.NotEqual(step.IdempotencyKey, step.IdempotencyKeyFor("refund"));
    }

    // The hash bytes behind "128813e8-..." hold 0xe5 at octet 6 and 0x58 at octet 8, so both stamps change them.
    [Fact]
    public void A_key_is_a_version_8_uuid_of_the_rfc_variant()
    {
        var key = new StepContext("charge-card", Job, 0, 0).IdempotencyKey;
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
        Assert.Throws<ArgumentException>(() => new StepContext("charge-card", Job, 0, 3).IdempotencyKeyFor(discriminator));

    [Fact]
    public void A_discriminator_past_128_characters_is_refused()
    {
        var step = new StepContext("charge-card", Job, 0, 3);

        Assert.Equal(36, step.IdempotencyKeyFor(new string('x', 128)).Length);
        Assert.Throws<ArgumentException>(() => step.IdempotencyKeyFor(new string('x', 129)));
    }

    [Fact]
    public void A_discriminator_in_any_script_gives_a_key_of_its_own_at_the_longest_name_and_text()
    {
        // The longest text the key hashes: a 128-character name and 128 code units of three UTF-8 bytes each.
        var step = new StepContext(new string('n', 128), Job, long.MaxValue, long.MaxValue);
        var widest = new string('\u6ce8', 128);

        var key = step.IdempotencyKeyFor(widest);

        Assert.Equal(36, key.Length);
        Assert.Equal(key, step.IdempotencyKeyFor(widest));
        Assert.NotEqual(key, step.IdempotencyKeyFor(new string('\u6ce8', 127) + "\u6587"));
        Assert.NotEqual(step.IdempotencyKeyFor("two words"), step.IdempotencyKeyFor("twowords"));
    }

    [Fact]
    public async Task The_recording_context_hands_its_steps_the_key_of_a_job_that_never_reset()
    {
        var ctx = new RecordingJobContext();
        string? seen = null;

        await ctx.RunStepAsync("charge", step =>
        {
            seen = step.IdempotencyKey;
            return Task.CompletedTask;
        });

        // The double's job ref is the empty uuid, and an ordinary step has no start: the hash of "000...000/charge/0/0".
        Assert.Equal("4a0c332b-10a9-8c24-9bfc-ee5b97be9f1a", seen);
    }
}
