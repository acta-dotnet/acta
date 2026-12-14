namespace Acta;

/// <summary>The record's decision.</summary>
[DbProjection]
internal sealed record RecordJobStepResponse(RecordJobStepOutcomeCode Outcome);
