namespace Acta;

/// <summary>Where the sequence stands once the floor is in place: the last number it has given out, or the floor.</summary>
internal sealed record EnsureSequenceResponse(long LastValue);
