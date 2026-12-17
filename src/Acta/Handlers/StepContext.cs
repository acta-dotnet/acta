using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Acta;

/// <summary>
/// The step a body runs for: its name, and an idempotency key for the step's outside effect. The key holds until the
/// step is recorded and for as long as its record stays: across a retry, a crash, a reclaim, a restart, and a later
/// firing that finishes the step. It is new after <c>ResetStateAsync</c>, and after a failed at-most-once step is
/// restarted. A reset has one limit: an attempt killed after its reset runs again and resets again, so its steps run
/// under new keys and a provider that took the first call sees a second one. Computing a key does no I/O.
/// </summary>
public readonly record struct StepContext
{
    private readonly JobRef _job;
    private readonly long _resetCount;
    private readonly long _startedExecutionNumber;

    /// <summary>
    /// <paramref name="resetCount"/> is the job's count of state resets, and <paramref name="startedExecutionNumber"/>
    /// the execution that started the step's row, 0 for a step with no stored start.
    /// </summary>
    internal StepContext(string name, JobRef job, long resetCount, long startedExecutionNumber)
    {
        Name = name;
        _job = job;
        _resetCount = resetCount;
        _startedExecutionNumber = startedExecutionNumber;
    }

    /// <summary>The step's name, as it is stored: trimmed and lowercased.</summary>
    public string Name { get; }

    /// <summary>
    /// The key to send with the step's effect, such as Stripe's <c>RequestOptions.IdempotencyKey</c>, or to keep in a
    /// unique column of the step's own write: a UUID (version 8) in its dashed lowercase form, 36 characters, from the
    /// job's UUID, the step's name, the job's count of state resets, and, for a step with a stored start (at-most-once,
    /// or <c>recordStart</c>), the execution that started it. A key from the business operation is the stronger choice
    /// where one exists, since two jobs for one order have two step keys.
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
    /// SHA-256 over the UTF-8 of <c>{job uuid}/{step name}/{reset count}/{started execution number}</c>, then
    /// <c>/{discriminator}</c> when there is one, its first 16 bytes stamped as a version 8 UUID (RFC 9562). A stored
    /// key, so it never changes.
    /// </summary>
    private string Key(string? discriminator)
    {
        // At most 586 bytes: a uuid's 32 digits, four separators, two numbers of at most 19 digits, a name of at most 128
        // ASCII characters, and a discriminator of at most 128 UTF-16 code units, each at most three bytes of UTF-8.
        Span<byte> text = stackalloc byte[5 * NameSyntax.ExtendedMaxLength];
        _job.Value.TryFormat(text, out var length, "N");
        text[length++] = (byte)'/';
        length += Encoding.UTF8.GetBytes(Name, text[length..]);
        text[length++] = (byte)'/';
        _resetCount.TryFormat(text[length..], out var digits, provider: CultureInfo.InvariantCulture);
        length += digits;
        text[length++] = (byte)'/';
        _startedExecutionNumber.TryFormat(text[length..], out digits, provider: CultureInfo.InvariantCulture);
        length += digits;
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
