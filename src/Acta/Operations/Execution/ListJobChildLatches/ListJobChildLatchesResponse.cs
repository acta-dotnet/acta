namespace Acta;

/// <summary>Every child-outcome latch on the parent job that is already Set.</summary>
internal sealed record ListJobChildLatchesResponse(IReadOnlyList<ListJobChildLatchesItem> Latches);
