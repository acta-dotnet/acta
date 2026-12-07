namespace Acta;

/// <summary>One bounded batch of a namespace's expired orphaned or retired per-occurrence schedules.</summary>
internal sealed record PurgeOrphanedSchedulesCommand(int NamespaceId, DateTime CutoffUtc, int BatchSize);
