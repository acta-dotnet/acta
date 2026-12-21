using System.Security.Cryptography;
using System.Text;

namespace Acta;

/// <summary>
/// The step a body runs for: its name, and an idempotency key for the step's outside effect. The key is made from the
/// job and the step's name alone, so a step keeps one key for as long as its job exists: across a retry, a crash, a
/// reclaim, a restart, a later firing, a state reset, and a deploy that changes how the step is stored. Computing a
/// key does no I/O.
/// </summary>
public readonly record struct StepContext
{
    private readonly JobRef _job;

    internal StepContext(string name, JobRef job)
    {
        Name = name;
        _job = job;
    }

    /// <summary>The step's name, as it is stored: trimmed and lowercased.</summary>
    public string Name { get; }

    /// <summary>
    /// The key to send with the step's effect, such as Stripe's <c>RequestOptions.IdempotencyKey</c>, or to keep in a
    /// unique column of the step's own write: a UUID (version 8) in its dashed lowercase form, 36 characters, made from
    /// the job's UUID and the step's name. A job that runs one step name again after <c>ResetStateAsync</c>, as a
    /// permanent job does at every firing, sends the same key each time, so such a step takes the firing or the period
    /// in its name. A key from the business operation is the stronger choice where one exists, since two jobs for one
    /// order have two step keys.
    /// </summary>
    public string IdempotencyKey => Key(discriminator: null);

    /// <summary>
    /// A key of its own for one of several effects a body has, such as a capture and a refund: the
    /// <see cref="IdempotencyKey"/> of this step and <paramref name="discriminator"/> together. A discriminator is a
    /// key (any text, trimmed, at most 128 UTF-16 code units) and holds no <c>/</c>.
    /// </summary>
    public string IdempotencyKeyFor(string discriminator)
    {
        discriminator = KeySyntax.Canonicalize(discriminator, nameof(discriminator));
        return discriminator.Contains('/', StringComparison.Ordinal)
            ? throw new ArgumentException("A discriminator must not hold '/'.", nameof(discriminator))
            : Key(discriminator);
    }

    /// <summary>
    /// SHA-256 over the UTF-8 of <c>{job uuid}/{step name}</c>, then <c>/{discriminator}</c> when there is one, its
    /// first 16 bytes stamped as a version 8 UUID (RFC 9562). A published form that never changes: the developer
    /// guide, "The key's derivation", states it byte for byte, and providers hold effects under the keys it gave.
    /// </summary>
    private string Key(string? discriminator)
    {
        // At most 546 bytes: a uuid's 32 digits, two separators, a name of at most 128 ASCII characters, and a
        // discriminator of at most 128 UTF-16 code units, each at most three bytes of UTF-8.
        Span<byte> text = stackalloc byte[5 * NameSyntax.ExtendedMaxLength];
        _job.Value.TryFormat(text, out var length, "N");
        text[length++] = (byte)'/';
        length += Encoding.UTF8.GetBytes(Name, text[length..]);
        if (discriminator is not null)
        {
            text[length++] = (byte)'/';
            length += Encoding.UTF8.GetBytes(discriminator, text[length..]);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(text[..length], hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80); // version 8
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // the RFC 9562 variant
        return new Guid(hash[..16], bigEndian: true).ToString();
    }
}
