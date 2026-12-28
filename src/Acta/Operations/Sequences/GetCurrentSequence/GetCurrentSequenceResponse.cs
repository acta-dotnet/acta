namespace Acta;

/// <summary>Where the sequence stands: the last number it has given out, or the floor it was stored at.</summary>
internal sealed record GetCurrentSequenceResponse(long LastValue);
