namespace Acta;

/// <summary>
/// Serializer contract for encoding values to bytes and decoding bytes back to typed values. Built-in serializers
/// occupy <see cref="JobPayloadFormat"/> ids 1 and 2 (<c>json</c>, <c>bytes</c>). A serializer of the application's
/// declares its format via <see cref="JobPayloadFormatDeclarationAttribute"/>, claims an id from 128 to 255, and
/// encodes the input and the result of the jobs that name that format on <c>[Job]</c>, nothing else of them: their step
/// results, progress, and typed variables and signal values are stored as JSON.
/// </summary>
public interface IJobPayloadSerializer
{
    /// <summary>
    /// The <see cref="JobPayloadFormat"/> this serializer owns, with the id and the name of the class's
    /// <see cref="JobPayloadFormatDeclarationAttribute"/>: nothing compares the two, and a job that names the format
    /// finds no serializer when the ids differ. Runtime dispatch keys on <see cref="JobPayloadFormat.Id"/>;
    /// <see cref="JobPayloadFormat.Name"/> is diagnostic metadata.
    /// </summary>
    JobPayloadFormat Format { get; }

    /// <summary>
    /// Serializes <paramref name="value"/> into a <see cref="JobPayload"/> whose <c>Format</c>
    /// matches this serializer.
    /// </summary>
    JobPayload Serialize<T>(T value);

    /// <summary>
    /// Deserializes <paramref name="payload"/> into <typeparamref name="T"/>. Implementations should
    /// compare <c>payload.Format.Id</c> against <c>Format.Id</c> (not value-equality on
    /// <see cref="JobPayloadFormat"/>) to avoid touching <see cref="JobPayloadFormat.Name"/> on the hot path.
    /// </summary>
    T Deserialize<T>(JobPayload payload);
}
